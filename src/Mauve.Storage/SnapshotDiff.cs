using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage;

/// <summary>The kind of a <see cref="SnapshotChange"/>.</summary>
public enum SnapshotChangeKind
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>The entry was added or modified; it carries full metadata.</summary>
    Upsert = 1,

    /// <summary>The entry was removed (an OCI whiteout).</summary>
    Delete = 2,

    /// <summary>The lower contents of the directory are hidden (an OCI opaque marker).</summary>
    Opaque = 3,
}

/// <summary>The type of a changed entry.</summary>
public enum SnapshotEntryType
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>A directory.</summary>
    Directory = 1,

    /// <summary>A regular file.</summary>
    RegularFile = 2,

    /// <summary>A symbolic link; <see cref="SnapshotChange.LinkTarget"/> holds the target.</summary>
    Symlink = 3,

    /// <summary>A hard link to the earlier change at <see cref="SnapshotChange.LinkTarget"/>.</summary>
    HardLink = 4,

    /// <summary>A character device.</summary>
    CharacterDevice = 5,

    /// <summary>A block device.</summary>
    BlockDevice = 6,

    /// <summary>A named pipe.</summary>
    Fifo = 7,
}

/// <summary>One change between a snapshot and its parent.</summary>
/// <param name="Kind">The change kind.</param>
/// <param name="Path">The relative path (empty for the root).</param>
/// <param name="Type">The entry type (<see cref="SnapshotEntryType.Directory"/> for <see cref="SnapshotChangeKind.Opaque"/>; unspecified for deletions).</param>
/// <param name="Metadata">Entry metadata for upserts.</param>
/// <param name="Size">Content length for regular files.</param>
/// <param name="LinkTarget">The symbolic link target or the hard link's first path.</param>
/// <param name="DeviceMajor">Device major number.</param>
/// <param name="DeviceMinor">Device minor number.</param>
public sealed record SnapshotChange(
    SnapshotChangeKind Kind,
    string Path,
    SnapshotEntryType Type,
    FileMetadata? Metadata,
    long Size,
    string? LinkTarget,
    uint DeviceMajor,
    uint DeviceMinor);

/// <summary>
/// Enumerates the changes a snapshot makes to its parent in deterministic depth-first, ordinal order:
/// within a directory, deletions precede additions, and a directory precedes its contents. The snapshot
/// must not be written while the diff is read. Dispose to release descriptors.
/// </summary>
public sealed class SnapshotDiff : IDisposable
{
    private readonly List<Fd> _fds;
    private readonly LayeredTree? _lower;
    private readonly Fd _content;
    private readonly Fd? _parent;
    private readonly string _opaqueAttribute;
    private readonly bool _ownership;
    private int _disposed;

    internal SnapshotDiff(List<Fd> fds, bool delta, bool hasParent, string opaqueAttribute, bool ownership)
    {
        _fds = fds;
        _opaqueAttribute = opaqueAttribute;
        _ownership = ownership;
        _content = fds[0];
        if (delta)
        {
            _lower = new LayeredTree(fds, opaqueAttribute);
        }
        else if (hasParent)
        {
            _parent = fds[1];
        }
    }

    /// <summary>Enumerates the changes.</summary>
    public IEnumerable<SnapshotChange> EnumerateChanges(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var state = new WalkState(cancellationToken);
        return _lower is not null ? WalkDelta(state, [], _content, 0) : WalkFull(state, [], _content, _parent, 0);
    }

    /// <summary>Opens the content of a regular-file <see cref="SnapshotChangeKind.Upsert"/> change.</summary>
    public Stream OpenContent(SnapshotChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (change.Kind != SnapshotChangeKind.Upsert || change.Type != SnapshotEntryType.RegularFile)
        {
            throw new ArgumentException("Only regular file upserts have content.", nameof(change));
        }

        return new FileStream(Fs.OpenHandle(_content, change.Path, LibC.OReadOnly | LibC.ONoFollow), FileAccess.Read, bufferSize: 0);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            foreach (var fd in _fds)
            {
                fd.Dispose();
            }
        }
    }

    internal static SnapshotDiff Open(StorageStore store, string id)
    {
        var delta = store.Backend.Format == TreeFormat.Delta;
        var chain = store.Snapshots.ChainIds(id);
        var ids = delta ? chain : [.. chain.Take(2)];
        var fds = new List<Fd>(ids.Count);
        try
        {
            foreach (var current in ids)
            {
                fds.Add(Fs.OpenDirectory(store.Layout.Snapshots, current + "/" + StorageBackend.DataName));
            }
        }
        catch
        {
            foreach (var fd in fds)
            {
                fd.Dispose();
            }

            throw;
        }

        return new SnapshotDiff(fds, delta, chain.Count > 1, store.IsRootless ? "user.overlay.opaque" : "trusted.overlay.opaque",
            !store.IsRootless || store.MapsOwnership);
    }

    private IEnumerable<SnapshotChange> WalkDelta(WalkState state, List<string> components, Fd directory, int depth)
    {
        ThrowIfTooDeep(depth);
        foreach (var name in SortedNames(directory))
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            if (!Fs.TryLstat(directory, name, out var stat) || stat.Type == LibC.SIfSock)
            {
                continue;
            }

            components.Add(name);
            var path = string.Join('/', components);
            if (stat.IsWhiteout)
            {
                foreach (var pending in state.Flush())
                {
                    yield return pending;
                }

                yield return new SnapshotChange(SnapshotChangeKind.Delete, path, SnapshotEntryType.RegularFile, null, 0, null, 0, 0);
            }
            else if (stat.IsDirectory)
            {
                var opaque = Xattrs.Get(directory, name, _opaqueAttribute) is [(byte)'y'];
                var mark = state.Pending.Count;
                var change = Upsert(directory, name, path, stat, state);
                var below = _lower!.Lookup(components, components.Count, firstLayer: 1);
                var unchanged = !opaque && below.Result == LayeredLookupResult.Found && below.Stat.IsDirectory &&
                    SameMetadata(stat, below.Stat) && SameAttributes(directory, name, _lower.Layers[below.Layer], path);
                if (unchanged)
                {
                    state.Pending.Add(change);
                }
                else
                {
                    foreach (var pending in state.Flush())
                    {
                        yield return pending;
                    }

                    yield return change;
                    if (opaque)
                    {
                        yield return change with { Kind = SnapshotChangeKind.Opaque, Metadata = null };
                    }
                }
                using (var child = Fs.OpenDirectory(directory, name))
                {
                    foreach (var nested in WalkDelta(state, components, child, depth + 1))
                    {
                        yield return nested;
                    }
                }

                state.Trim(mark);
            }
            else
            {
                foreach (var pending in state.Flush())
                {
                    yield return pending;
                }

                yield return Upsert(directory, name, path, stat, state);
            }

            components.RemoveAt(components.Count - 1);
        }
    }

    private IEnumerable<SnapshotChange> WalkFull(WalkState state, List<string> components, Fd directory, Fd? baseDirectory, int depth)
    {
        ThrowIfTooDeep(depth);
        var names = SortedNames(directory);
        if (baseDirectory is not null)
        {
            var present = names.ToHashSet(StringComparer.Ordinal);
            foreach (var removed in SortedNames(baseDirectory).Where(name => !present.Contains(name)))
            {
                foreach (var pending in state.Flush())
                {
                    yield return pending;
                }

                components.Add(removed);
                yield return new SnapshotChange(SnapshotChangeKind.Delete, string.Join('/', components), SnapshotEntryType.RegularFile, null, 0, null, 0, 0);
                components.RemoveAt(components.Count - 1);
            }
        }

        foreach (var name in names)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            if (!Fs.TryLstat(directory, name, out var stat) || stat.Type == LibC.SIfSock)
            {
                continue;
            }

            components.Add(name);
            var path = string.Join('/', components);
            FsStat old = default;
            var existed = baseDirectory is not null && Fs.TryLstat(baseDirectory, name, out old);
            if (existed && old.Type != stat.Type)
            {
                foreach (var pending in state.Flush())
                {
                    yield return pending;
                }

                yield return new SnapshotChange(SnapshotChangeKind.Delete, path, SnapshotEntryType.RegularFile, null, 0, null, 0, 0);
                existed = false;
            }

            if (stat.IsDirectory)
            {
                var mark = state.Pending.Count;
                var change = Upsert(directory, name, path, stat, state);
                if (existed && SameMetadata(stat, old) && SameAttributes(directory, name, baseDirectory!, name))
                {
                    state.Pending.Add(change);
                }
                else
                {
                    foreach (var pending in state.Flush())
                    {
                        yield return pending;
                    }

                    yield return change;
                }
                using (var child = Fs.OpenDirectory(directory, name))
                {
                    var baseChild = existed ? Fs.OpenDirectory(baseDirectory!, name) : null;
                    try
                    {
                        foreach (var nested in WalkFull(state, components, child, baseChild, depth + 1))
                        {
                            yield return nested;
                        }
                    }
                    finally
                    {
                        baseChild?.Dispose();
                    }
                }

                state.Trim(mark);
            }
            else if (!existed || !SameEntry(directory, name, stat, baseDirectory!, old))
            {
                foreach (var pending in state.Flush())
                {
                    yield return pending;
                }

                yield return Upsert(directory, name, path, stat, state);
            }

            components.RemoveAt(components.Count - 1);
        }
    }

    private SnapshotChange Upsert(Fd directory, string name, string path, FsStat stat, WalkState state)
    {
        if (stat.IsRegular && stat.LinkCount > 1)
        {
            if (state.Links.TryGetValue(stat.Inode, out var first))
            {
                return new SnapshotChange(SnapshotChangeKind.Upsert, path, SnapshotEntryType.HardLink, Metadata(directory, name, stat), 0, first, 0, 0);
            }

            state.Links[stat.Inode] = path;
        }

        var type = stat.Type switch
        {
            LibC.SIfDir => SnapshotEntryType.Directory,
            LibC.SIfReg => SnapshotEntryType.RegularFile,
            LibC.SIfLnk => SnapshotEntryType.Symlink,
            LibC.SIfChr => SnapshotEntryType.CharacterDevice,
            LibC.SIfBlk => SnapshotEntryType.BlockDevice,
            _ => SnapshotEntryType.Fifo,
        };
        var device = type is SnapshotEntryType.CharacterDevice or SnapshotEntryType.BlockDevice;
        return new SnapshotChange(
            SnapshotChangeKind.Upsert,
            path,
            type,
            Metadata(directory, name, stat),
            type == SnapshotEntryType.RegularFile ? stat.Size : 0,
            stat.IsSymlink ? Fs.ReadLink(directory, name) : null,
            device ? stat.DeviceMajor : 0,
            device ? stat.DeviceMinor : 0);
    }

    private FileMetadata Metadata(Fd directory, string name, FsStat stat)
    {
        var attributes = new List<KeyValuePair<string, byte[]>>();
        foreach (var attribute in Xattrs.List(directory, name))
        {
            if (!attribute.StartsWith("trusted.overlay.", StringComparison.Ordinal) && !attribute.StartsWith("user.overlay.", StringComparison.Ordinal) &&
                Xattrs.Get(directory, name, attribute) is { } value)
            {
                attributes.Add(new(attribute, value));
            }
        }

        return new FileMetadata
        {
            Mode = stat.Permissions,
            UserId = _ownership ? stat.UserId : 0,
            GroupId = _ownership ? stat.GroupId : 0,
            ModifiedTime = DateTimeOffset.FromUnixTimeSeconds(stat.ModifySeconds).AddTicks(stat.ModifyNanoseconds / 100),
            ExtendedAttributes = attributes,
        };
    }

    private static bool SameMetadata(FsStat a, FsStat b) =>
        a.Mode == b.Mode && a.UserId == b.UserId && a.GroupId == b.GroupId &&
        a.ModifySeconds == b.ModifySeconds && a.ModifyNanoseconds == b.ModifyNanoseconds;

    private static bool SameAttributes(Fd directoryA, string nameA, Fd directoryB, string nameB)
    {
        var a = Xattrs.List(directoryA, nameA).Where(static n => !n.Contains(".overlay.", StringComparison.Ordinal)).ToList();
        var b = Xattrs.List(directoryB, nameB).Where(static n => !n.Contains(".overlay.", StringComparison.Ordinal)).ToList();
        return a.SequenceEqual(b, StringComparer.Ordinal) &&
            a.All(attribute => (Xattrs.Get(directoryA, nameA, attribute) ?? []).AsSpan().SequenceEqual(Xattrs.Get(directoryB, nameB, attribute)));
    }

    private static bool SameEntry(Fd directory, string name, FsStat stat, Fd baseDirectory, FsStat old)
    {
        if (!SameMetadata(stat, old) || stat.Size != old.Size || stat.DeviceMajor != old.DeviceMajor || stat.DeviceMinor != old.DeviceMinor ||
            !SameAttributes(directory, name, baseDirectory, name))
        {
            return false;
        }

        if (stat.IsSymlink)
        {
            return Fs.ReadLink(directory, name) == Fs.ReadLink(baseDirectory, name);
        }

        if (!stat.IsRegular || stat.Size == 0)
        {
            return true;
        }

        // Snapshots of the same inode (btrfs) keep the change time; otherwise compare data when
        // timestamps cannot distinguish edits (whole-second times are typical for unpacked layers).
        if (stat.Inode == old.Inode && stat.ChangeSeconds == old.ChangeSeconds && stat.ChangeNanoseconds == old.ChangeNanoseconds)
        {
            return true;
        }

        return stat.ModifyNanoseconds != 0 || SameContent(directory, name, baseDirectory, stat.Size);
    }

    private static unsafe bool SameContent(Fd directory, string name, Fd baseDirectory, long size)
    {
        using var a = Fs.Open(directory, name, LibC.OReadOnly | LibC.ONoFollow);
        using var b = Fs.Open(baseDirectory, name, LibC.OReadOnly | LibC.ONoFollow);
        const int Chunk = 64 * 1024;
        var bufferA = System.Buffers.ArrayPool<byte>.Shared.Rent(Chunk);
        var bufferB = System.Buffers.ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            for (long offset = 0; offset < size;)
            {
                var length = (int)Math.Min(Chunk, size - offset);
                nint readA;
                nint readB;
                fixed (byte* pa = bufferA)
                fixed (byte* pb = bufferB)
                {
                    readA = LibC.PRead(a.Value, pa, (nuint)length, offset);
                    readB = LibC.PRead(b.Value, pb, (nuint)length, offset);
                }

                if (readA <= 0 || readA != readB || !bufferA.AsSpan(0, (int)readA).SequenceEqual(bufferB.AsSpan(0, (int)readB)))
                {
                    return false;
                }

                offset += readA;
            }

            return true;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(bufferA);
            System.Buffers.ArrayPool<byte>.Shared.Return(bufferB);
        }
    }

    private static List<string> SortedNames(Fd directory)
    {
        var names = Fs.ReadDirectory(directory).Select(static entry => entry.Name).ToList();
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    private static void ThrowIfTooDeep(int depth)
    {
        if (depth > 4096)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, "directory tree is too deep to diff");
        }
    }

    private sealed class WalkState(CancellationToken cancellationToken)
    {
        public CancellationToken CancellationToken { get; } = cancellationToken;

        public Dictionary<ulong, string> Links { get; } = [];

        /// <summary>Unchanged ancestor directories emitted only when a descendant changes.</summary>
        public List<SnapshotChange> Pending { get; } = [];

        public List<SnapshotChange> Flush()
        {
            var result = Pending.ToList();
            Pending.Clear();
            return result;
        }

        public void Trim(int count)
        {
            if (Pending.Count > count)
            {
                Pending.RemoveRange(count, Pending.Count - count);
            }
        }
    }
}
