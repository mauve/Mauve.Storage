using Mauve.Storage.Interop;

namespace Mauve.Storage.Trees;

/// <summary>
/// Read-only lookup across a stack of layer trees (index 0 is the top) with overlayfs semantics:
/// a character device 0:0 whiteout hides lower entries, an opaque directory hides lower directory
/// contents, and a non-directory hides everything below it.
/// </summary>
internal sealed class LayeredTree(IReadOnlyList<Fd> layers, string opaqueAttribute)
{
    public IReadOnlyList<Fd> Layers => layers;

    public string OpaqueAttribute => opaqueAttribute;

    /// <summary>Looks up the first <paramref name="count"/> components using layers from <paramref name="firstLayer"/>.</summary>
    public LayeredLookup Lookup(IReadOnlyList<string> components, int count, int firstLayer = 0)
    {
        if (count == 0)
        {
            return firstLayer < layers.Count
                ? new LayeredLookup(LayeredLookupResult.Found, 0, firstLayer, Fs.Fstat(layers[firstLayer]), string.Empty)
                : new LayeredLookup(LayeredLookupResult.Missing, 0, -1, default, string.Empty);
        }

        var active = new List<int>(layers.Count);
        for (var layer = firstLayer; layer < layers.Count; layer++)
        {
            active.Add(layer);
        }

        var path = string.Empty;
        for (var index = 0; index < count; index++)
        {
            path = Fs.Join(path, components[index]);
            var foundLayer = -1;
            FsStat found = default;
            var next = new List<int>(active.Count);
            foreach (var layer in active)
            {
                if (!Fs.TryLstat(layers[layer], path, out var stat))
                {
                    continue;
                }

                if (stat.IsWhiteout || (foundLayer >= 0 && !stat.IsDirectory))
                {
                    break;
                }

                if (foundLayer < 0)
                {
                    foundLayer = layer;
                    found = stat;
                    if (!stat.IsDirectory)
                    {
                        break;
                    }
                }

                next.Add(layer);
                if (IsOpaque(layer, path))
                {
                    break;
                }
            }

            if (foundLayer < 0)
            {
                return new LayeredLookup(LayeredLookupResult.Missing, index, -1, default, path);
            }

            if (index < count - 1 && !found.IsDirectory)
            {
                return new LayeredLookup(LayeredLookupResult.NotDirectory, index, foundLayer, found, path);
            }

            if (index == count - 1)
            {
                return new LayeredLookup(LayeredLookupResult.Found, index, foundLayer, found, path);
            }

            active = next;
        }

        throw new InvalidOperationException();
    }

    public bool IsOpaque(int layer, string path) =>
        layers.Count > 1 && Xattrs.Get(layers[layer], path, opaqueAttribute) is [(byte)'y'];
}

internal enum LayeredLookupResult
{
    Found,
    Missing,
    NotDirectory,
}

/// <summary>A lookup result; <see cref="Index"/> is the last examined component.</summary>
internal readonly record struct LayeredLookup(LayeredLookupResult Result, int Index, int Layer, FsStat Stat, string Path);

/// <summary>Validates and splits relative tree paths.</summary>
internal static class TreePaths
{
    public const int MaximumPathLength = 4096;
    public const int MaximumNameLength = 255;

    /// <summary>Splits a relative, normalized path into components; the empty path is the root.</summary>
    public static string[] Split(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0)
        {
            return [];
        }

        if (path.Length > MaximumPathLength || path[0] == '/' || path.Contains('\0', StringComparison.Ordinal))
        {
            throw Rejected(path, "the path must be relative, at most 4096 characters, and contain no NUL");
        }

        var components = path.Split('/');
        foreach (var component in components)
        {
            if (component.Length == 0 || component is "." or ".." || System.Text.Encoding.UTF8.GetByteCount(component) > MaximumNameLength)
            {
                throw Rejected(path, "the path must be normalized (no empty, '.', or '..' components, names at most 255 bytes)");
            }
        }

        return components;
    }

    public static string Join(IReadOnlyList<string> components, int count) => string.Join('/', components.Take(count));

    /// <summary>Resolves <paramref name="target"/> relative to the directory <paramref name="components"/>[..count] with in-root semantics.</summary>
    public static List<string> ResolveInRoot(IReadOnlyList<string> components, int count, string target)
    {
        var result = new List<string>();
        if (!target.StartsWith('/'))
        {
            result.AddRange(components.Take(count));
        }

        foreach (var part in target.Split('/'))
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (result.Count > 0)
                {
                    result.RemoveAt(result.Count - 1);
                }

                continue;
            }

            result.Add(part);
        }

        return result;
    }

    public static StorageException Rejected(string path, string reason) =>
        new(StorageErrorCodes.LayerRejected, $"'{Fs.Bounded(path)}': {reason}");
}
