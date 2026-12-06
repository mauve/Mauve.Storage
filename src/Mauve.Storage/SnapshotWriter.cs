using System.Buffers;
using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage;

/// <summary>How a <see cref="SnapshotWriter"/> applies entry ownership.</summary>
public enum OwnershipMode
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>Apply the entry's user and group IDs. Requires <see cref="StorageIdentity.Root"/>.</summary>
    Preserve = 1,

    /// <summary>Ignore entry ownership; every entry is owned by the writing user. Required for rootless stores.</summary>
    Squash = 2,
}

/// <summary>How a <see cref="SnapshotWriter"/> treats symbolic links in the parent components of an entry path.</summary>
public enum ParentSymlinkPolicy
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>Resolve them inside the snapshot root (absolute targets and <c>..</c> never escape the root).</summary>
    ResolveInRoot = 1,

    /// <summary>Reject the entry with <c>MS-STORAGE-0007</c>.</summary>
    Reject = 2,
}

/// <summary>The type of a special file created by <see cref="SnapshotWriter.CreateNode"/>.</summary>
public enum SnapshotNodeType
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>A character device.</summary>
    CharacterDevice = 1,

    /// <summary>A block device.</summary>
    BlockDevice = 2,

    /// <summary>A named pipe.</summary>
    Fifo = 3,
}

/// <summary>Options for <see cref="ActiveSnapshot.OpenWriter"/>.</summary>
public sealed record SnapshotWriterOptions
{
    /// <summary>Preserve ownership and resolve parent symbolic links in-root.</summary>
    public static SnapshotWriterOptions Default { get; } = new();

    /// <summary>Ownership handling. Defaults to <see cref="OwnershipMode.Preserve"/>; rootless stores require <see cref="OwnershipMode.Squash"/>.</summary>
    public OwnershipMode Ownership { get; init; } = OwnershipMode.Preserve;

    /// <summary>Parent symbolic link handling. Defaults to <see cref="ParentSymlinkPolicy.ResolveInRoot"/>.</summary>
    public ParentSymlinkPolicy ParentSymlinks { get; init; } = ParentSymlinkPolicy.ResolveInRoot;
}

/// <summary>Metadata applied to an entry written by <see cref="SnapshotWriter"/>.</summary>
public sealed record FileMetadata
{
    /// <summary>Permission bits including set-user-ID, set-group-ID, and sticky (<c>07777</c> mask).</summary>
    public uint Mode { get; init; } = 0x1ED;

    /// <summary>The owning user ID (ignored with <see cref="OwnershipMode.Squash"/>).</summary>
    public uint UserId { get; init; }

    /// <summary>The owning group ID (ignored with <see cref="OwnershipMode.Squash"/>).</summary>
    public uint GroupId { get; init; }

    /// <summary>The modification time; access time is set to the same value.</summary>
    public DateTimeOffset ModifiedTime { get; init; } = DateTimeOffset.UnixEpoch;

    /// <summary>
    /// Extended attributes. Names must be in the <c>user.</c>, <c>trusted.</c>, or <c>security.</c> namespace;
    /// <c>*.overlay.*</c> names are always rejected because they control overlayfs.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, byte[]>> ExtendedAttributes { get; init; } = [];
}

/// <summary>
/// Applies OCI layer semantics to an <see cref="ActiveSnapshot"/>: entries replace what lower layers
/// contain, <see cref="Whiteout"/> hides a lower entry, and <see cref="MarkOpaque"/> hides the lower
/// contents of a directory. Entries written in this writer are never hidden by its own whiteouts.
/// Paths are relative and normalized (<c>usr/bin/env</c>); the empty path is the root directory.
/// Call <see cref="Complete"/> before committing.
/// </summary>
/// <remarks>
/// On <see cref="TreeFormat.Delta"/> stores (overlay) the writer records whiteouts as character device
/// 0:0 and opaque directories as an <c>overlay.opaque</c> attribute, copying lower directories up as
/// needed. On <see cref="TreeFormat.Full"/> stores it edits the cloned tree directly.
/// </remarks>
public sealed class SnapshotWriter : IDisposable
{
    private const int MaximumSymlinkResolutions = 40;
    private const int BufferSize = 128 * 1024;

    private readonly ActiveSnapshot _snapshot;
    private readonly SnapshotWriterOptions _options;
    private readonly LayeredTree _tree;
    private readonly List<Fd> _fds = [];
    private readonly Fd _upper;
    private readonly bool _delta;
    private readonly bool _rootless;
    private readonly HashSet<string> _created = new(StringComparer.Ordinal);
    private readonly HashSet<string> _touched = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _directoryTimes = new(StringComparer.Ordinal);
    private int _state;

    internal SnapshotWriter(ActiveSnapshot snapshot, SnapshotWriterOptions options)
    {
        _snapshot = snapshot;
        _options = options;
        var store = snapshot.Store;
        _rootless = store.IsRootless;
        if (_rootless && !store.MapsOwnership && options.Ownership != OwnershipMode.Squash)
        {
            throw new StorageException(StorageErrorCodes.Unsupported, "rootless stores require OwnershipMode.Squash");
        }

        _delta = store.Backend.Format == TreeFormat.Delta;
        try
        {
            using (store.EnterShared(CancellationToken.None))
            {
                var ids = _delta ? store.Snapshots.ChainIds(snapshot.Id) : [snapshot.Id];
                foreach (var id in ids)
                {
                    _fds.Add(Fs.OpenDirectory(store.Layout.Snapshots, id + "/" + StorageBackend.DataName));
                }
            }
        }
        catch
        {
            DisposeFds();
            throw;
        }

        _upper = _fds[0];
        _tree = new LayeredTree(_fds, _rootless ? "user.overlay.opaque" : "trusted.overlay.opaque");
    }

    /// <summary>The number of entries written so far.</summary>
    public long EntryCount { get; private set; }

    /// <summary>The number of file content bytes written so far.</summary>
    public long ContentBytes { get; private set; }

    /// <summary>Creates <paramref name="path"/> as a directory, or updates the metadata of an existing directory.</summary>
    public void CreateDirectory(string path, FileMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ThrowIfNotWritable();
        ValidateMetadata(path, metadata);
        var components = Resolve(path);
        if (components.Count == 0)
        {
            ApplyDirectoryMetadata(_upper, string.Empty, metadata);
            return;
        }

        using var parent = EnsureDirectories(components, components.Count - 1);
        var name = components[^1];
        var key = TreePaths.Join(components, components.Count);
        var replacedWhiteout = PrepareTarget(parent, name, key, directory: true, out var existingDirectory);
        if (!existingDirectory)
        {
            Fs.Mkdir(parent, name, 0x1C0);
        }

        using (var directory = Fs.OpenDirectory(parent, name))
        {
            if (replacedWhiteout)
            {
                Xattrs.Set(directory, string.Empty, _tree.OpaqueAttribute, "y"u8);
            }

            ApplyDirectoryMetadata(directory, key, metadata);
        }

        Record(key);
    }

    /// <summary>Creates or replaces the regular file <paramref name="path"/> with exactly <paramref name="size"/> bytes from <paramref name="content"/>.</summary>
    /// <exception cref="StorageException"><paramref name="content"/> ended early (<c>MS-STORAGE-0007</c>).</exception>
    public async ValueTask WriteFileAsync(string path, FileMetadata metadata, Stream content, long size, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        ThrowIfNotWritable();
        ValidateMetadata(path, metadata);
        var (parent, name, key) = PrepareEntry(path);
        using (parent)
        {
            using var file = Fs.Open(parent, name, LibC.OWriteOnly | LibC.OCreate | LibC.OExclusive | LibC.ONoFollow, 0x180);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                var remaining = size;
                while (remaining > 0)
                {
                    var read = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw TreePaths.Rejected(path, $"content ended {remaining} bytes early");
                    }

                    Fs.WriteAll(file, buffer.AsSpan(0, read));
                    remaining -= read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            ApplyMetadata(file, string.Empty, metadata, isSymlink: false);
        }

        ContentBytes += size;
        Record(key);
    }

    /// <summary>Creates or replaces the symbolic link <paramref name="path"/> pointing at <paramref name="target"/> (stored verbatim).</summary>
    public void CreateSymlink(string path, string target, FileMetadata metadata)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(metadata);
        ThrowIfNotWritable();
        if (target.Length > TreePaths.MaximumPathLength || target.Contains('\0', StringComparison.Ordinal))
        {
            throw TreePaths.Rejected(path, "invalid symbolic link target");
        }

        ValidateMetadata(path, metadata);
        var (parent, name, key) = PrepareEntry(path);
        using (parent)
        {
            Fs.Symlink(target, parent, name);
            ApplyMetadata(parent, name, metadata, isSymlink: true);
        }

        Record(key);
    }

    /// <summary>Creates a device node or named pipe. Device nodes require <see cref="StorageIdentity.Root"/>.</summary>
    public void CreateNode(string path, SnapshotNodeType type, uint major, uint minor, FileMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(metadata);
        ThrowIfNotWritable();
        var fileType = type switch
        {
            SnapshotNodeType.CharacterDevice => LibC.SIfChr,
            SnapshotNodeType.BlockDevice => LibC.SIfBlk,
            SnapshotNodeType.Fifo => LibC.SIfIfo,
            SnapshotNodeType.None => throw new ArgumentOutOfRangeException(nameof(type)),
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
        if (type != SnapshotNodeType.Fifo && _rootless)
        {
            throw new StorageException(StorageErrorCodes.Unsupported, $"'{Fs.Bounded(path)}': rootless stores cannot create device nodes");
        }

        if (type == SnapshotNodeType.CharacterDevice && major == 0 && minor == 0)
        {
            throw TreePaths.Rejected(path, "character device 0:0 is reserved for whiteouts; use Whiteout");
        }

        ValidateMetadata(path, metadata);
        var (parent, name, key) = PrepareEntry(path);
        using (parent)
        {
            if (LibC.MknodAt(parent.Value, name, fileType | 0x180, type == SnapshotNodeType.Fifo ? 0 : LibC.MakeDevice(major, minor)) != 0)
            {
                throw Fs.LastError("mknod", path);
            }

            ApplyMetadata(parent, name, metadata, isSymlink: false);
        }

        Record(key);
    }

    /// <summary>Creates <paramref name="path"/> as a hard link to the existing non-directory <paramref name="target"/>.</summary>
    public void CreateHardLink(string path, string target)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(target);
        ThrowIfNotWritable();
        var targetComponents = Resolve(target);
        if (targetComponents.Count == 0)
        {
            throw TreePaths.Rejected(path, "hard link target is the root");
        }

        var lookup = _tree.Lookup(targetComponents, targetComponents.Count);
        if (lookup.Result != LayeredLookupResult.Found || lookup.Stat.IsDirectory)
        {
            throw TreePaths.Rejected(path, $"hard link target '{Fs.Bounded(target)}' is not an existing non-directory");
        }

        var targetKey = TreePaths.Join(targetComponents, targetComponents.Count);
        if (lookup.Layer > 0)
        {
            CopyUp(targetComponents, lookup);
        }

        var linkComponents = Resolve(path);
        if (linkComponents.Count == 0)
        {
            throw TreePaths.Rejected(path, "cannot replace the root");
        }

        var linkKey = TreePaths.Join(linkComponents, linkComponents.Count);
        if (linkKey == targetKey)
        {
            return;
        }

        using var linkParent = EnsureDirectories(linkComponents, linkComponents.Count - 1);
        _ = PrepareTarget(linkParent, linkComponents[^1], linkKey, directory: false, out _);
        using var targetParent = Fs.OpenDirectory(_upper, TreePaths.Join(targetComponents, targetComponents.Count - 1));
        if (LibC.LinkAt(targetParent.Value, targetComponents[^1], linkParent.Value, linkComponents[^1], 0) != 0)
        {
            throw Fs.LastError("link", path);
        }

        Record(linkKey);
    }

    /// <summary>
    /// Hides the lower entry at <paramref name="path"/> (an OCI <c>.wh.</c> whiteout). Entries written by this
    /// writer stay visible; whiting out a missing entry is a no-op.
    /// </summary>
    public void Whiteout(string path)
    {
        ThrowIfNotWritable();
        var components = Resolve(path);
        if (components.Count == 0)
        {
            throw TreePaths.Rejected(path, "cannot white out the root");
        }

        var key = TreePaths.Join(components, components.Count);
        if (!_delta)
        {
            if (_touched.Contains(key) || _created.Contains(key))
            {
                if (Fs.TryLstat(_upper, key, out var own) && own.IsDirectory)
                {
                    Prune(key);
                }

                return;
            }

            var (parentKey, name) = Fs.Split(key);
            if (Fs.TryLstat(_upper, key, out _))
            {
                using var parent = Fs.OpenDirectory(_upper, parentKey);
                TreeRemover.Remove(parent, name, CancellationToken.None);
            }

            EntryCount++;
            return;
        }

        if (Fs.TryLstat(_upper, key, out var stat))
        {
            if (stat.IsDirectory)
            {
                using var directory = Fs.OpenDirectory(_upper, key);
                Xattrs.Set(directory, string.Empty, _tree.OpaqueAttribute, "y"u8);
            }

            EntryCount++;
            return;
        }

        if (_tree.Lookup(components, components.Count, firstLayer: 1).Result != LayeredLookupResult.Found)
        {
            EntryCount++;
            return;
        }

        using (var parent = EnsureDirectories(components, components.Count - 1))
        {
            if (LibC.MknodAt(parent.Value, components[^1], LibC.SIfChr, 0) != 0)
            {
                throw Fs.LastError("mknod whiteout", path);
            }
        }

        EntryCount++;
    }

    /// <summary>Hides all lower contents of directory <paramref name="path"/> (an OCI <c>.wh..wh..opq</c> marker).</summary>
    public void MarkOpaque(string path)
    {
        ThrowIfNotWritable();
        var components = Resolve(path);
        var key = TreePaths.Join(components, components.Count);
        using (var directory = EnsureDirectories(components, components.Count))
        {
            if (_delta && components.Count > 0)
            {
                Xattrs.Set(directory, string.Empty, _tree.OpaqueAttribute, "y"u8);
            }
        }

        if (_delta && components.Count == 0)
        {
            throw TreePaths.Rejected(path, "the root directory cannot be opaque on overlay stores");
        }

        if (!_delta)
        {
            Prune(key);
        }

        EntryCount++;
    }

    /// <summary>Applies deferred directory timestamps. The writer cannot be used afterwards.</summary>
    public void Complete()
    {
        ThrowIfNotWritable();
        foreach (var (path, time) in _directoryTimes.OrderByDescending(static entry => entry.Key.Count(static c => c == '/')).ThenByDescending(static entry => entry.Key.Length))
        {
            if (path.Length == 0)
            {
                SetTimes(_upper, string.Empty, time);
            }
            else
            {
                SetDirectoryTimes(path, time);
            }
        }

        _state = 1;
    }

    private void SetDirectoryTimes(string path, DateTimeOffset time)
    {
        using var directory = Fs.TryOpenDirectory(_upper, path);
        if (directory != null)
        {
            SetTimes(directory, string.Empty, time);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_state != 2)
        {
            _state = 2;
            DisposeFds();
        }
    }

    private static void SetTimes(Fd directory, string name, DateTimeOffset time)
    {
        var seconds = time.ToUnixTimeSeconds();
        var nanoseconds = (uint)((time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks - (seconds * TimeSpan.TicksPerSecond)) * 100);
        Fs.SetTimes(directory, name, seconds, nanoseconds);
    }

    private void ValidateMetadata(string path, FileMetadata metadata)
    {
        if ((metadata.Mode & ~0xFFFu) != 0)
        {
            throw TreePaths.Rejected(path, "mode may contain only permission, set-ID, and sticky bits");
        }

        foreach (var (name, value) in metadata.ExtendedAttributes)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!(name.StartsWith("user.", StringComparison.Ordinal) || name.StartsWith("trusted.", StringComparison.Ordinal) || name.StartsWith("security.", StringComparison.Ordinal)) ||
                name.Length > 255 || value.Length > Xattrs.MaximumValueLength)
            {
                throw TreePaths.Rejected(path, $"extended attribute '{Fs.Bounded(name)}' is not allowed");
            }

            if (name.StartsWith("trusted.overlay.", StringComparison.Ordinal) || name.StartsWith("user.overlay.", StringComparison.Ordinal))
            {
                throw TreePaths.Rejected(path, $"extended attribute '{name}' controls overlayfs and cannot be written");
            }

            if (_rootless && name.StartsWith("trusted.", StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorCodes.Unsupported, $"'{Fs.Bounded(path)}': rootless stores cannot write trusted.* attributes");
            }
        }
    }

    private (Fd Parent, string Name, string Key) PrepareEntry(string path)
    {
        var components = Resolve(path);
        if (components.Count == 0)
        {
            throw TreePaths.Rejected(path, "only a directory can replace the root");
        }

        var parent = EnsureDirectories(components, components.Count - 1);
        try
        {
            var key = TreePaths.Join(components, components.Count);
            _ = PrepareTarget(parent, components[^1], key, directory: false, out _);
            return (parent, components[^1], key);
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Looks up <paramref name="path"/> in the merged tree with in-root semantics. Parent symbolic links are
    /// always resolved; the final component is followed only when <paramref name="followFinal"/> is set.
    /// </summary>
    /// <returns><see langword="true"/> when the entry exists; <paramref name="resolved"/> is the in-root path that was examined.</returns>
    internal bool TryLookup(string path, bool followFinal, out string resolved, out FsStat stat)
    {
        List<string> components = [.. TreePaths.Split(path)];
        for (var resolutions = 0; resolutions <= MaximumSymlinkResolutions; resolutions++)
        {
            resolved = TreePaths.Join(components, components.Count);
            var lookup = _tree.Lookup(components, components.Count);
            switch (lookup.Result)
            {
                case LayeredLookupResult.Missing:
                    stat = default;
                    return false;
                case LayeredLookupResult.Found when !lookup.Stat.IsSymlink || !followFinal:
                    stat = lookup.Stat;
                    return true;
                case LayeredLookupResult.NotDirectory when !lookup.Stat.IsSymlink:
                    stat = default;
                    return false;
                case LayeredLookupResult.Found:
                case LayeredLookupResult.NotDirectory:
                    var target = Fs.ReadLink(_tree.Layers[lookup.Layer], lookup.Path);
                    var next = TreePaths.ResolveInRoot(components, lookup.Index, target);
                    next.AddRange(components.Skip(lookup.Index + 1));
                    components = next;
                    break;
                default:
                    throw new InvalidOperationException();
            }
        }

        throw TreePaths.Rejected(path, "too many levels of symbolic links");
    }

    /// <summary>Resolves parent symbolic links; the final component is never followed.</summary>
    private List<string> Resolve(string path)
    {
        List<string> components = [.. TreePaths.Split(path)];
        for (var resolutions = 0; ; resolutions++)
        {
            if (components.Count <= 1)
            {
                return components;
            }

            var lookup = _tree.Lookup(components, components.Count - 1);
            if (lookup.Result != LayeredLookupResult.NotDirectory)
            {
                return components;
            }

            if (!lookup.Stat.IsSymlink)
            {
                throw TreePaths.Rejected(path, $"parent '{Fs.Bounded(lookup.Path)}' is not a directory");
            }

            if (_options.ParentSymlinks == ParentSymlinkPolicy.Reject)
            {
                throw TreePaths.Rejected(path, $"parent '{Fs.Bounded(lookup.Path)}' is a symbolic link");
            }

            if (resolutions >= MaximumSymlinkResolutions)
            {
                throw TreePaths.Rejected(path, "too many levels of symbolic links");
            }

            var target = Fs.ReadLink(_tree.Layers[lookup.Layer], lookup.Path);
            var resolved = TreePaths.ResolveInRoot(components, lookup.Index, target);
            resolved.AddRange(components.Skip(lookup.Index + 1));
            if (resolved.Count == 0 || string.Join('/', resolved).Length > TreePaths.MaximumPathLength)
            {
                throw TreePaths.Rejected(path, "symbolic link resolution produced an invalid path");
            }

            components = resolved;
        }
    }

    /// <summary>Ensures the first <paramref name="count"/> components exist as directories in the upper tree and opens the last.</summary>
    private Fd EnsureDirectories(List<string> components, int count)
    {
        var current = Fs.OpenDirectory(_upper, string.Empty);
        try
        {
            for (var index = 0; index < count; index++)
            {
                var name = components[index];
                var key = TreePaths.Join(components, index + 1);
                if (Fs.TryLstat(current, name, out var stat))
                {
                    if (stat.IsWhiteout && _delta)
                    {
                        _ = Fs.TryUnlink(current, name);
                        Fs.Mkdir(current, name, 0x1ED);
                        using (var directory = Fs.OpenDirectory(current, name))
                        {
                            Xattrs.Set(directory, string.Empty, _tree.OpaqueAttribute, "y"u8);
                        }

                        Record(key);
                    }
                    else if (!stat.IsDirectory)
                    {
                        throw TreePaths.Rejected(key, "parent is not a directory");
                    }
                }
                else
                {
                    var lower = _tree.Lookup(components, index + 1, firstLayer: 1);
                    Fs.Mkdir(current, name, 0x1C0);
                    using var directory = Fs.OpenDirectory(current, name);
                    if (lower.Result == LayeredLookupResult.Found && lower.Stat.IsDirectory)
                    {
                        CopyMetadata(_tree.Layers[lower.Layer], key, directory, string.Empty, lower.Stat);
                        MarkTouched(key);
                    }
                    else
                    {
                        Fs.Chmod(directory, 0x1ED);
                        Record(key);
                    }
                }

                var next = Fs.OpenDirectory(current, name);
                current.Dispose();
                current = next;
            }

            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    /// <summary>Removes whatever the upper tree has at <paramref name="name"/> unless it is a directory being updated.</summary>
    /// <returns><see langword="true"/> when a whiteout was replaced (the new directory must become opaque).</returns>
    private bool PrepareTarget(Fd parent, string name, string key, bool directory, out bool existingDirectory)
    {
        existingDirectory = false;
        if (!Fs.TryLstat(parent, name, out var stat))
        {
            return false;
        }

        if (stat.IsWhiteout && _delta)
        {
            _ = Fs.TryUnlink(parent, name);
            return directory;
        }

        if (stat.IsDirectory && directory)
        {
            existingDirectory = true;
            return false;
        }

        if (stat.IsDirectory && (_created.Contains(key) || _touched.Contains(key)) && !_delta)
        {
            Prune(key);
        }

        TreeRemover.Remove(parent, name, CancellationToken.None);
        return false;
    }

    private void CopyUp(List<string> components, LayeredLookup lookup)
    {
        if (!lookup.Stat.IsRegular && !lookup.Stat.IsSymlink)
        {
            throw TreePaths.Rejected(lookup.Path, "only regular files and symbolic links can be hard-linked from a lower layer");
        }

        var lower = _tree.Layers[lookup.Layer];
        using var parent = EnsureDirectories(components, components.Count - 1);
        var name = components[^1];
        if (lookup.Stat.IsSymlink)
        {
            Fs.Symlink(Fs.ReadLink(lower, lookup.Path), parent, name);
            CopyMetadata(lower, lookup.Path, parent, name, lookup.Stat);
            return;
        }

        using var input = Fs.Open(lower, lookup.Path, LibC.OReadOnly | LibC.ONoFollow);
        using var output = Fs.Open(parent, name, LibC.OWriteOnly | LibC.OCreate | LibC.OExclusive | LibC.ONoFollow, 0x180);
        TreeCloner.CloneFileData(input, output, lookup.Stat.Size, allowCopy: true);
        CopyMetadata(lower, lookup.Path, output, string.Empty, lookup.Stat);
    }

    private void CopyMetadata(Fd sourceDirectory, string sourcePath, Fd destinationDirectory, string destinationName, FsStat stat)
    {
        if (_options.Ownership == OwnershipMode.Preserve)
        {
            Fs.Chown(destinationDirectory, destinationName, stat.UserId, stat.GroupId);
        }

        if (!stat.IsSymlink)
        {
            if (destinationName.Length == 0)
            {
                Fs.Chmod(destinationDirectory, stat.Permissions);
            }
            else if (LibC.FchmodAt(destinationDirectory.Value, destinationName, stat.Permissions, 0) != 0)
            {
                throw Fs.LastError("chmod", destinationName);
            }
        }

        foreach (var attribute in Xattrs.List(sourceDirectory, sourcePath))
        {
            if (attribute.StartsWith("trusted.overlay.", StringComparison.Ordinal) || attribute.StartsWith("user.overlay.", StringComparison.Ordinal))
            {
                continue;
            }

            if (Xattrs.Get(sourceDirectory, sourcePath, attribute) is { } value)
            {
                Xattrs.Set(destinationDirectory, destinationName, attribute, value);
            }
        }

        Fs.SetTimes(destinationDirectory, destinationName, stat.ModifySeconds, stat.ModifyNanoseconds);
    }

    private void ApplyDirectoryMetadata(Fd directory, string key, FileMetadata metadata)
    {
        ApplyMetadata(directory, string.Empty, metadata, isSymlink: false, applyTimes: false);
        _directoryTimes[key] = metadata.ModifiedTime;
    }

    private void ApplyMetadata(Fd directory, string name, FileMetadata metadata, bool isSymlink, bool applyTimes = true)
    {
        if (_options.Ownership == OwnershipMode.Preserve)
        {
            Fs.Chown(directory, name, metadata.UserId, metadata.GroupId);
        }

        if (!isSymlink)
        {
            if (name.Length == 0)
            {
                Fs.Chmod(directory, metadata.Mode);
            }
            else if (LibC.FchmodAt(directory.Value, name, metadata.Mode, 0) != 0)
            {
                throw Fs.LastError("chmod", name);
            }
        }

        foreach (var (attribute, value) in metadata.ExtendedAttributes)
        {
            Xattrs.Set(directory, name, attribute, value);
        }

        if (applyTimes)
        {
            SetTimes(directory, name, metadata.ModifiedTime);
        }
    }

    private void Record(string key)
    {
        EntryCount++;
        if (_created.Add(key))
        {
            MarkTouched(key);
        }
    }

    private void MarkTouched(string key)
    {
        var index = key.LastIndexOf('/');
        while (index > 0)
        {
            if (!_touched.Add(key[..index]))
            {
                break;
            }

            index = key.LastIndexOf('/', index - 1);
        }

        _ = _touched.Add(string.Empty);
    }

    /// <summary>Full format only: removes pre-existing entries beneath <paramref name="key"/> that this writer did not create.</summary>
    private void Prune(string key)
    {
        using var directory = Fs.OpenDirectory(_upper, key);
        foreach (var (name, _) in Fs.ReadDirectory(directory))
        {
            var child = Fs.Join(key, name);
            if (_created.Contains(child) || _touched.Contains(child))
            {
                if (Fs.TryLstat(directory, name, out var stat) && stat.IsDirectory)
                {
                    Prune(child);
                }

                continue;
            }

            TreeRemover.Remove(directory, name, CancellationToken.None);
        }
    }

    private void ThrowIfNotWritable()
    {
        ObjectDisposedException.ThrowIf(_state == 2, this);
        if (_state == 1)
        {
            throw new InvalidOperationException("The writer was completed.");
        }

        _snapshot.ThrowIfNotActive();
    }

    private void DisposeFds()
    {
        foreach (var fd in _fds)
        {
            fd.Dispose();
        }

        _fds.Clear();
    }
}
