using System.Diagnostics;
using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage;

/// <summary>Mark/sweep collection and LRU eviction. Every method runs under the exclusive store lock.</summary>
internal sealed class GarbageCollector(StorageStore store, GcOptions options)
{
    private readonly StoreLayout _layout = store.Layout;
    private readonly SnapshotStore _snapshots = store.Snapshots;
    private int _removedBlobs;
    private int _removedSnapshots;
    private long _reclaimed;

    public GcResult Run(CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        PurgeTemporary(cancellationToken);
        var (leasedSnapshots, leasedBlobs) = Lease.ReadLive(_layout, removeDead: false, onDead: null);
        var references = store.References.Enumerate().ToList();
        var rootedKeys = references.Where(static r => r.Target.Snapshot is not null).Select(static r => r.Target.Snapshot!.Value).ToHashSet();
        var rootedBlobs = references.Where(static r => r.Target.Blob is not null).Select(static r => r.Target.Blob!.Value.ToString()).ToHashSet(StringComparer.Ordinal);
        rootedBlobs.UnionWith(leasedBlobs);
        var now = DateTimeOffset.UtcNow;

        RemoveUnrootedWorkingSnapshots(leasedSnapshots, rootedKeys, now, cancellationToken);
        RemoveOrphans(leasedSnapshots, now, cancellationToken);

        var targetsMet = true;
        var eviction = options.Eviction ?? store.Options.Eviction;
        if (eviction.IsEnabled)
        {
            targetsMet = Evict(eviction, leasedSnapshots, rootedKeys, rootedBlobs, cancellationToken);
        }

        StorageLog.GarbageCollected(store.Logger, _removedBlobs, _removedSnapshots, _reclaimed, stopwatch.ElapsedMilliseconds);
        return new GcResult(_removedBlobs, _removedSnapshots, _reclaimed, targetsMet);
    }

    /// <summary>Removes dead leases, abandoned temporary entries, unlocked ingest files, and the trash.</summary>
    public void PurgeTemporary(CancellationToken cancellationToken)
    {
        _ = Lease.ReadLive(_layout, removeDead: true, onDead: name => Discard(_layout.Leases, name, "dead lease"));
        foreach (var directory in new[] { _layout.Root, _layout.Names, _layout.Active, _layout.Committed, _layout.Views, _layout.References, _layout.Leases, _layout.Snapshots })
        {
            foreach (var (name, _) in Fs.ReadDirectory(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (name.StartsWith(".tmp-", StringComparison.Ordinal))
                {
                    Discard(directory, name, "abandoned temporary entry");
                }
            }
        }

        foreach (var (name, _) in Fs.ReadDirectory(_layout.Ingest))
        {
            cancellationToken.ThrowIfCancellationRequested();
            PurgeIngestEntry(name);
        }

        foreach (var (name, _) in Fs.ReadDirectory(_layout.Trash))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Discard(_layout.Trash, name, "trash");
        }
    }

    private void RemoveUnrootedWorkingSnapshots(HashSet<string> leased, HashSet<SnapshotKey> rooted, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var (kind, key, id) in _snapshots.EnumerateNames().ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (kind == SnapshotKind.Committed || leased.Contains(id) || rooted.Contains(key) ||
                now - _snapshots.LastUsed(id) < options.MinimumAge || _snapshots.HasChildren(id))
            {
                continue;
            }

            RemoveNamed(kind, key, id);
        }
    }

    private void RemoveOrphans(HashSet<string> leased, DateTimeOffset now, CancellationToken cancellationToken)
    {
        bool progress;
        do
        {
            progress = false;
            var named = _snapshots.EnumerateNames().Select(static n => n.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var (name, _) in Fs.ReadDirectory(_layout.Snapshots))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!SnapshotStore.IsId(name) || named.Contains(name) || leased.Contains(name) || _snapshots.HasChildren(name))
                {
                    continue;
                }

                var age = Fs.TryLstat(_layout.Snapshots, name, out var stat)
                    ? now - DateTimeOffset.FromUnixTimeSeconds(stat.ModifySeconds)
                    : TimeSpan.MaxValue;
                if (age < options.MinimumAge && now - _snapshots.LastUsed(name) < options.MinimumAge)
                {
                    continue;
                }

                var size = _snapshots.CachedSize(name) ?? 0;
                StorageLog.EntryDiscarded(store.Logger, "snapshots/" + name, "orphaned snapshot");
                _snapshots.RemoveDirectory(name);
                _removedSnapshots++;
                _reclaimed += size;
                StorageMetrics.RecordReclaimed("snapshot", size);
                progress = true;
            }
        }
        while (progress);
    }

    private bool Evict(EvictionPolicy policy, HashSet<string> leased, HashSet<SnapshotKey> rooted, HashSet<string> rootedBlobs, CancellationToken cancellationToken)
    {
        var statfs = Fs.StatFs(_layout.Root);
        var free = (long)statfs.AvailableBlocks * statfs.BlockSize;
        var used = store.Blobs.MeasureAll() + _snapshots.MeasureAll(cancellationToken);
        var blobs = store.Blobs.Enumerate()
            .Where(blob => !rootedBlobs.Contains(blob.Digest.ToString()))
            .Select(blob => (Blob: blob, Used: BlobLastUsed(blob.Digest)))
            .ToList();

        while (!TargetsMet(policy, free, used))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var live = MarkLive(leased, rooted);
            var (Key, Id, Used) = _snapshots.EnumerateNames()
                .Where(n => n.Kind == SnapshotKind.Committed && !live.Contains(n.Id) && !_snapshots.HasChildren(n.Id))
                .Select(n => (n.Key, n.Id, Used: _snapshots.LastUsed(n.Id)))
                .OrderBy(static n => n.Used)
                .FirstOrDefault();
            var blobIndex = -1;
            for (var i = 0; i < blobs.Count; i++)
            {
                if (blobIndex < 0 || blobs[i].Used < blobs[blobIndex].Used)
                {
                    blobIndex = i;
                }
            }

            long size;
            if (Id is not null && (blobIndex < 0 || Used <= blobs[blobIndex].Used))
            {
                size = _snapshots.CachedSize(Id) ?? 0;
                RemoveNamed(SnapshotKind.Committed, Key, Id);
                StorageMetrics.RecordReclaimed("snapshot", size);
            }
            else if (blobIndex >= 0)
            {
                var blob = blobs[blobIndex].Blob;
                blobs.RemoveAt(blobIndex);
                size = blob.Size;
                if (!Fs.TryUnlink(_layout.Blobs(blob.Digest.Algorithm), blob.Digest.Hex))
                {
                    continue;
                }

                _removedBlobs++;
                _reclaimed += size;
                StorageMetrics.RecordReclaimed("blob", size);
            }
            else
            {
                break;
            }

            free += size;
            used -= size;
        }

        if (TargetsMet(policy, free, used))
        {
            return true;
        }

        var remaining = Math.Max(policy.MinimumFreeBytes - free, policy.MaximumStoreBytes > 0 ? used - policy.MaximumStoreBytes : 0);
        StorageLog.CapacityExhausted(store.Logger, remaining, free);
        return false;
    }

    private static bool TargetsMet(EvictionPolicy policy, long free, long used) =>
        (policy.MinimumFreeBytes <= 0 || free >= policy.MinimumFreeBytes) &&
        (policy.MaximumStoreBytes <= 0 || used <= policy.MaximumStoreBytes);

    private HashSet<string> MarkLive(HashSet<string> leased, HashSet<SnapshotKey> rooted)
    {
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (kind, key, id) in _snapshots.EnumerateNames())
        {
            if (kind != SnapshotKind.Committed || leased.Contains(id) || rooted.Contains(key))
            {
                live.UnionWith(_snapshots.ChainIds(id));
            }
        }

        foreach (var id in leased)
        {
            if (SnapshotStore.IsId(id) && Fs.TryLstat(_layout.Snapshots, id, out _))
            {
                live.UnionWith(_snapshots.ChainIds(id));
            }
        }

        return live;
    }

    private DateTimeOffset BlobLastUsed(Digest digest) =>
        Fs.TryLstat(_layout.Blobs(digest.Algorithm), digest.Hex, out var stat)
            ? DateTimeOffset.FromUnixTimeSeconds(stat.ModifySeconds)
            : DateTimeOffset.UnixEpoch;

    private void RemoveNamed(SnapshotKind kind, SnapshotKey key, string id)
    {
        var directory = kind switch
        {
            SnapshotKind.Active => _layout.Active,
            SnapshotKind.Committed => _layout.Committed,
            SnapshotKind.View => _layout.Views,
            SnapshotKind.None => throw new ArgumentOutOfRangeException(nameof(kind)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var size = kind == SnapshotKind.Committed ? _snapshots.CachedSize(id) ?? 0 : 0;
        _ = Fs.TryUnlink(directory, key.Encode());
        Fs.Fsync(directory);
        _snapshots.RemoveDirectory(id);
        _removedSnapshots++;
        _reclaimed += size;
    }

    private void PurgeIngestEntry(string name)
    {
        using var file = Fs.TryOpen(_layout.Ingest, name, LibC.OReadWrite | LibC.ONoFollow, 0, out _);
        if (file == null)
        {
            Discard(_layout.Ingest, name, "abandoned ingest entry");
        }
        else if (Fs.TryLock(file, LibC.LockExclusive))
        {
            _ = Fs.TryUnlink(_layout.Ingest, name);
        }
    }

    private void Discard(Fd directory, string name, string reason)
    {
        try
        {
            TreeRemover.Remove(directory, name, CancellationToken.None);
        }
        catch (StorageException exception)
        {
            StorageLog.EntryDiscarded(store.Logger, name, reason + ": " + exception.Message);
        }
    }
}
