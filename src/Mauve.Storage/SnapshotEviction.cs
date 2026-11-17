using Mauve.Storage.Trees;

namespace Mauve.Storage;

internal sealed class SnapshotEviction(StorageStore store, int maximumEntries = 100_000)
{
    public SnapshotKey? Evict(CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumEntries);
        var snapshots = store.Snapshots;
        var layout = store.Layout;
        var remaining = maximumEntries;
        var names = new List<(SnapshotKind Kind, SnapshotKey Key, string Id)>();
        foreach (var (kind, directory) in new[]
        {
            (SnapshotKind.Active, layout.Active),
            (SnapshotKind.Committed, layout.Committed),
            (SnapshotKind.View, layout.Views),
        })
        {
            foreach (var (encoded, _) in ReadDirectory(directory, ref remaining))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!SnapshotKey.TryDecode(encoded, out var key) ||
                    SnapshotStore.TryResolve(directory, key) is not { } id ||
                    snapshots.ReadKey(id) != key)
                {
                    throw InvalidMetadata();
                }

                names.Add((kind, key, id));
            }
        }

        var parents = new HashSet<string>(StringComparer.Ordinal);
        var parentById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, _) in ReadDirectory(layout.Snapshots, ref remaining))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SnapshotStore.IsId(id))
            {
                throw InvalidMetadata();
            }

            using (var directory = Fs.OpenDirectory(layout.Snapshots, id))
            {
                if (Fs.TryLstat(directory, SnapshotStore.ParentName, out var parent) && !parent.IsSymlink)
                {
                    throw InvalidMetadata();
                }
            }

            if (snapshots.ReadParentId(id) is { } parentId)
            {
                using (Fs.OpenDirectory(layout.Snapshots, parentId))
                {
                    _ = parents.Add(parentId);
                    parentById.Add(id, parentId);
                }
            }
        }

        var checkedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in parentById.Keys)
        {
            var path = new HashSet<string>(StringComparer.Ordinal);
            var current = id;
            while (!checkedIds.Contains(current) && parentById.TryGetValue(current, out var parentId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!path.Add(current))
                {
                    throw InvalidMetadata();
                }

                current = parentId;
            }

            checkedIds.UnionWith(path);
        }

        var namedKeys = names.Select(static name => name.Key).ToHashSet();
        var rooted = new HashSet<SnapshotKey>();
        foreach (var (encoded, _) in ReadDirectory(layout.References, ref remaining))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceName.TryDecode(encoded, out _) ||
                !Fs.TryReadLink(layout.References, encoded, out var value) ||
                !ReferenceTarget.TryParse(value, out var target))
            {
                throw InvalidMetadata();
            }

            if (target.Snapshot is { } key)
            {
                if (!namedKeys.Contains(key))
                {
                    throw InvalidMetadata();
                }

                _ = rooted.Add(key);
            }
        }

        var (leased, _) = Lease.ReadLive(layout, removeDead: false, onDead: null, maximumEntries: remaining);
        (SnapshotKey Key, string Id, long Seconds, uint Nanoseconds)? oldest = null;
        foreach (var (kind, key, id) in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (kind != SnapshotKind.Committed || leased.Contains(id) || rooted.Contains(key) || parents.Contains(id))
            {
                continue;
            }

            if (!Fs.TryLstat(layout.Snapshots, id + "/" + SnapshotStore.UsedName, out var used) ||
                !used.IsRegular || used.ModifyNanoseconds >= 1_000_000_000)
            {
                throw InvalidMetadata();
            }

            if (oldest is null || used.ModifySeconds < oldest.Value.Seconds ||
                (used.ModifySeconds == oldest.Value.Seconds && used.ModifyNanoseconds < oldest.Value.Nanoseconds) ||
                (used.ModifySeconds == oldest.Value.Seconds && used.ModifyNanoseconds == oldest.Value.Nanoseconds &&
                 StringComparer.Ordinal.Compare(key.Value, oldest.Value.Key.Value) < 0))
            {
                oldest = (key, id, used.ModifySeconds, used.ModifyNanoseconds);
            }
        }

        if (oldest is not { } victim)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!Fs.TryUnlink(layout.Committed, victim.Key.Encode()))
        {
            throw InvalidMetadata();
        }

        Fs.Fsync(layout.Committed);
        store.BackendImplementation.Remove(layout.Snapshots, victim.Id, CancellationToken.None);
        return victim.Key;
    }

    private static StorageException InvalidMetadata() =>
        new(StorageErrorCodes.IoFailed, "Snapshot eviction encountered missing or invalid store metadata.");

    private static List<(string Name, byte Type)> ReadDirectory(Fd directory, ref int remaining)
    {
        var entries = Fs.ReadDirectory(directory, remaining);
        remaining -= entries.Count;
        return entries;
    }
}
