using System.Collections.ObjectModel;

namespace Mauve.Storage.Trees;

/// <summary>Contained lookup across immutable overlay delta trees, nearest layer first.</summary>
internal sealed class ContainedLayeredTreeReader(IReadOnlyList<Fd> layers, string opaqueAttribute)
{
    private const int MaximumLinks = 40;
    private const int MaximumLayerChecks = 100_000;

    public (FsStat Metadata, string? LinkTarget)? Stat(string path)
    {
        var result = Resolve(path, followFinalLink: false, new Budget());
        return result is null ? null : (result.Metadata, result.LinkTarget);
    }

    public (FsStat Metadata, string? LinkTarget)? StatNoLinks(string path)
    {
        var result = Resolve(path, followFinalLink: false, new Budget(), noLinks: true);
        return result is null ? null : (result.Metadata, result.LinkTarget);
    }

    public long CopyFileNoLinks(
        string path, Stream destination, long maximumBytes, CancellationToken cancellationToken, Action? onSelected = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumBytes is < 0 or > 32L * 1024 * 1024 * 1024)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the requested copy limit is invalid");
        }

        if (!destination.CanWrite)
        {
            throw new ArgumentException("The destination stream must be writable.", nameof(destination));
        }

        var result = Resolve(path, followFinalLink: false, new Budget(), noLinks: true) ??
            throw new StorageException(StorageErrorCodes.NotFound, "the requested snapshot entry is missing");
        if (!result.Metadata.IsRegular)
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "the requested snapshot entry is not a regular file");
        }

        onSelected?.Invoke();
        return ContainedTreeReader.CopyFileNoLinks(
            layers[result.Layer], result.Path, destination, maximumBytes, cancellationToken, expected: result.Metadata);
    }

    public void ConsumeFileNoLinks(
        string path, long maximumBytes, Action<Stream, long> consume, CancellationToken cancellationToken)
    {
        var result = Resolve(path, followFinalLink: false, new Budget(), noLinks: true) ??
            throw new StorageException(StorageErrorCodes.NotFound, "the requested snapshot entry is missing");
        if (!result.Metadata.IsRegular)
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "the requested snapshot entry is not a regular file");
        }

        ContainedTreeReader.ConsumeFileNoLinks(
            layers[result.Layer], result.Path, maximumBytes, consume, cancellationToken, result.Metadata);
    }

    public byte[] ReadFile(string path, int maximumBytes)
    {
        if (maximumBytes is < 0 or > 16 * 1024 * 1024)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the requested read limit is invalid");
        }

        var result = Resolve(path, followFinalLink: true, new Budget()) ??
            throw new StorageException(StorageErrorCodes.NotFound, "the requested snapshot entry is missing");
        return ContainedTreeReader.ReadFile(layers[result.Layer], result.Path, maximumBytes);
    }

    public IReadOnlyList<string> List(string path, int maximumEntries) =>
        ListCore(path, maximumEntries, noLinks: false);

    public IReadOnlyList<string> ListNoLinks(string path, int maximumEntries) =>
        ListCore(path, maximumEntries, noLinks: true);

    private ReadOnlyCollection<string> ListCore(string path, int maximumEntries, bool noLinks)
    {
        if (maximumEntries is < 0 or > 100_000)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "the requested directory entry limit is invalid");
        }

        var budget = new Budget();
        var result = Resolve(path, followFinalLink: true, budget, noLinks) ??
            throw new StorageException(StorageErrorCodes.NotFound, "the requested snapshot directory is missing");
        if (!result.Metadata.IsDirectory)
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "the requested snapshot entry is not a directory");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var layer in result.Directories)
        {
            budget.Check();
            var entries = noLinks
                ? ContainedTreeReader.ListNoLinks(layers[layer], result.Path, 100_000)
                : ContainedTreeReader.List(layers[layer], result.Path, 100_000);
            foreach (var name in entries)
            {
                budget.Check();
                _ = names.Add(name);
            }
        }

        var visible = new List<string>();
        foreach (var name in names)
        {
            var child = result.Path.Length == 0 ? name : result.Path + "/" + name;
            if (Lookup(child, result.Directories, budget, noLinks) is not null)
            {
                if (visible.Count == maximumEntries)
                {
                    throw new StorageException(StorageErrorCodes.LimitExceeded, "the directory exceeds the entry limit");
                }

                visible.Add(name);
            }
        }

        visible.Sort(StringComparer.Ordinal);
        return visible.AsReadOnly();
    }

    private Resolved? Resolve(string path, bool followFinalLink, Budget budget, bool noLinks = false)
    {
        ContainedTreeReader.ValidatePath(path);
        var pending = TreePaths.Split(path).ToList();
        var links = 0;
        while (true)
        {
            var active = RootDirectories(budget, noLinks);
            if (pending.Count == 0)
            {
                var (metadata, target) = ContainedTreeReader.Stat(layers[0], string.Empty) ??
                    throw new StorageException(StorageErrorCodes.IoFailed, "the snapshot root could not be verified");
                return new Resolved(0, string.Empty, metadata, target, active);
            }

            var prefix = new List<string>();
            var restart = false;
            for (var index = 0; index < pending.Count; index++)
            {
                prefix.Add(pending[index]);
                var currentPath = string.Join('/', prefix);
                var found = Lookup(currentPath, active, budget, noLinks);
                if (found is null)
                {
                    return null;
                }

                var final = index == pending.Count - 1;
                if (found.Metadata.IsSymlink && (!final || followFinalLink))
                {
                    if (noLinks)
                    {
                        throw new StorageException(StorageErrorCodes.LayerRejected, "the snapshot path contains a symbolic link");
                    }

                    if (++links > MaximumLinks || found.LinkTarget is null)
                    {
                        throw new StorageException(StorageErrorCodes.LayerRejected, "the snapshot symlink limit was exceeded");
                    }

                    var target = TreePaths.ResolveInRoot(prefix, prefix.Count - 1, found.LinkTarget);
                    target.AddRange(pending.Skip(index + 1));
                    var resolvedPath = string.Join('/', target);
                    ContainedTreeReader.ValidatePath(resolvedPath);
                    pending = target;
                    restart = true;
                    break;
                }

                if (final)
                {
                    return found;
                }

                if (!found.Metadata.IsDirectory)
                {
                    return null;
                }

                active = found.Directories;
            }

            if (!restart)
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "the snapshot path could not be resolved");
            }
        }
    }

    private List<int> RootDirectories(Budget budget, bool noLinks)
    {
        var result = new List<int>(layers.Count);
        for (var layer = 0; layer < layers.Count; layer++)
        {
            budget.Check();
            result.Add(layer);
            if (ContainedTreeReader.IsOpaque(layers[layer], string.Empty, opaqueAttribute, noLinks))
            {
                break;
            }
        }

        return result;
    }

    private Resolved? Lookup(string path, IReadOnlyList<int> active, Budget budget, bool noLinks = false)
    {
        (FsStat Metadata, string? LinkTarget)? first = null;
        var firstLayer = -1;
        var directories = new List<int>();
        foreach (var layer in active)
        {
            budget.Check();
            var entry = noLinks
                ? ContainedTreeReader.StatNoLinks(layers[layer], path)
                : ContainedTreeReader.Stat(layers[layer], path);
            if (entry is null)
            {
                continue;
            }

            var stat = entry.Value.Metadata;
            if (stat.IsWhiteout || (first is not null && !stat.IsDirectory))
            {
                break;
            }

            if (first is null)
            {
                first = entry;
                firstLayer = layer;
                if (!stat.IsDirectory)
                {
                    break;
                }
            }

            directories.Add(layer);
            if (ContainedTreeReader.IsOpaque(layers[layer], path, opaqueAttribute, noLinks))
            {
                break;
            }
        }

        return first is null ? null : new Resolved(firstLayer, path, first.Value.Metadata, first.Value.LinkTarget, directories);
    }

    private sealed record Resolved(int Layer, string Path, FsStat Metadata, string? LinkTarget, List<int> Directories);

    private sealed class Budget
    {
        private int _remaining = MaximumLayerChecks;

        public void Check()
        {
            if (_remaining-- == 0)
            {
                throw new StorageException(StorageErrorCodes.LimitExceeded, "the snapshot lookup work limit was exceeded");
            }
        }
    }
}
