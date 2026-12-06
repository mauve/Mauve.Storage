using System.Runtime.InteropServices;
using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage;

/// <summary>The lifecycle state of a snapshot.</summary>
public enum SnapshotKind
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>Writable; created by <see cref="SnapshotStore.PrepareAsync"/>.</summary>
    Active = 1,

    /// <summary>Immutable; created by <see cref="ActiveSnapshot.CommitAsync"/>.</summary>
    Committed = 2,

    /// <summary>A read-only view of a committed snapshot; created by <see cref="SnapshotStore.ViewAsync"/>.</summary>
    View = 3,
}

/// <summary>Snapshot metadata.</summary>
/// <param name="Key">The snapshot key.</param>
/// <param name="Kind">The lifecycle state.</param>
/// <param name="Parent">The committed parent, if any.</param>
/// <param name="LastUsed">The last time the snapshot was prepared on, viewed, or committed (LRU order).</param>
/// <param name="Size">Bytes used by the snapshot's own data for committed snapshots; <see langword="null"/> otherwise.</param>
public sealed record SnapshotInfo(SnapshotKey Key, SnapshotKind Kind, SnapshotKey? Parent, DateTimeOffset LastUsed, long? Size);

/// <summary>Byte usage of a snapshot.</summary>
/// <param name="Bytes">Allocated bytes of the snapshot's own data.</param>
/// <param name="QuotaBytes">The applied quota, if any.</param>
public sealed record SnapshotUsage(long Bytes, long? QuotaBytes);

/// <summary>
/// Typed snapshot management in the style of a containerd snapshotter: writable <em>active</em>
/// snapshots are prepared on a committed parent, written, and committed to new immutable keys.
/// </summary>
public sealed class SnapshotStore
{
    internal const string ParentName = "parent";
    internal const string UsedName = "used";
    internal const string SizeName = "size";
    internal const string KeyName = "key";
    internal const string QuotaName = "quota";
    private const string OciUnpackProvenanceName = "oci-unpack-provenance";

    private readonly StorageStore _store;

    internal SnapshotStore(StorageStore store)
    {
        _store = store;
    }

    internal enum CommitPhase
    {
        BeforeMetadataWrite,
        BeforeActiveSync,
        BeforeCommittedSync,
        BeforeRollbackRename,
        BeforeRollbackSync,
    }

    internal Action<CommitPhase>? CommitTestHook { get; set; }

    /// <summary>
    /// Creates a writable snapshot <paramref name="key"/> on top of committed <paramref name="parent"/>
    /// (or empty). The snapshot is protected by <paramref name="lease"/> and removed when the returned
    /// handle is disposed without <see cref="ActiveSnapshot.CommitAsync"/> or <see cref="ActiveSnapshot.Release"/>.
    /// </summary>
    /// <exception cref="StorageException">
    /// The key exists (<c>MS-STORAGE-0005</c>), the parent is missing or not committed (<c>MS-STORAGE-0004</c>),
    /// the chain is too deep (<c>MS-STORAGE-0015</c>), or the quota is unavailable (<c>MS-STORAGE-0009</c>).
    /// </exception>
    public ValueTask<ActiveSnapshot> PrepareAsync(SnapshotKey key, SnapshotKey? parent, PrepareOptions? options, Lease lease, CancellationToken cancellationToken = default)
    {
        options ??= PrepareOptions.Default;
        _ = key.Value;
        ArgumentNullException.ThrowIfNull(lease);
        lease.ThrowIfInvalid(_store);
        if (options.OciUnpackProvenance is { } provenance &&
            (!Digest.TryParse(provenance, out var parsedProvenance) || parsedProvenance.Algorithm != DigestAlgorithm.Sha256))
        {
            throw new ArgumentException("OCI unpack provenance must be a canonical SHA-256 digest.", nameof(options));
        }

        if (options.QuotaBytes is { } quota)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quota, nameof(options));
            if (!_store.Backend.Supports(StorageCapabilities.Quota))
            {
                throw new StorageException(StorageErrorCodes.QuotaUnavailable, $"the {_store.Backend.Kind} backend cannot enforce quotas on this store");
            }
        }

        using var guard = _store.EnterShared(cancellationToken);
        var id = Fs.RandomId();
        lease.ProtectSnapshot(id);
        var snapshots = _store.Layout.Snapshots;
        var created = false;
        try
        {
            string? parentId;
            using (var names = LockNames(cancellationToken))
            {
                parentId = parent is { } parentKey ? ResolveCommitted(parentKey) : null;
                var depth = parentId is null ? 0 : ChainIds(parentId).Count;
                if (depth >= _store.Backend.MaximumChainDepth)
                {
                    throw new StorageException(StorageErrorCodes.ChainTooDeep, $"snapshot chain depth {depth + 1} exceeds the {_store.Backend.Kind} limit of {_store.Backend.MaximumChainDepth}");
                }

                ThrowIfKeyExists(key);
                Fs.Mkdir(snapshots, id, 0x1ED);
                created = true;
                if (parentId is not null)
                {
                    using var directory = Fs.OpenDirectory(snapshots, id);
                    Fs.Symlink("../" + parentId, directory, ParentName);
                }
            }

            using (var directory = Fs.OpenDirectory(snapshots, id))
            {
                if (parentId is null)
                {
                    _store.BackendImplementation.CreateEmpty(directory, options.QuotaBytes);
                }
                else
                {
                    using var parentDirectory = Fs.OpenDirectory(snapshots, parentId);
                    _store.BackendImplementation.CreateChild(directory, parentDirectory, options.QuotaBytes, cancellationToken);
                    Touch(snapshots, parentId);
                }

                if (options.QuotaBytes is { } bytes)
                {
                    Fs.WriteFileAtomic(directory, QuotaName, System.Text.Encoding.ASCII.GetBytes(bytes.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }

                if (options.OciUnpackProvenance is { } provenanceToWrite)
                {
                    Fs.WriteFileAtomic(directory, OciUnpackProvenanceName, System.Text.Encoding.ASCII.GetBytes(provenanceToWrite));
                }

                Fs.WriteFileAtomic(directory, KeyName, System.Text.Encoding.UTF8.GetBytes(key.Value));
                Fs.WriteFileAtomic(directory, UsedName, []);
                Fs.Fsync(directory);
            }

            Fs.Fsync(snapshots);
            PublishName(_store.Layout.Active, key, id, cancellationToken);
        }
        catch
        {
            if (created)
            {
                RemoveDirectory(id);
            }

            lease.ReleaseSnapshot(id);
            throw;
        }

        return new ValueTask<ActiveSnapshot>(new ActiveSnapshot(_store, key, id, parent, lease));
    }

    /// <summary>
    /// Creates a read-only view <paramref name="key"/> of committed <paramref name="parent"/>. Views have no
    /// data of their own; the returned handle removes the view when disposed.
    /// </summary>
    public ValueTask<ViewSnapshot> ViewAsync(SnapshotKey key, SnapshotKey parent, Lease lease, CancellationToken cancellationToken = default)
    {
        _ = key.Value;
        ArgumentNullException.ThrowIfNull(lease);
        lease.ThrowIfInvalid(_store);
        using var guard = _store.EnterShared(cancellationToken);
        var id = Fs.RandomId();
        lease.ProtectSnapshot(id);
        var snapshots = _store.Layout.Snapshots;
        var created = false;
        try
        {
            string parentId;
            using (var names = LockNames(cancellationToken))
            {
                parentId = ResolveCommitted(parent);
                ThrowIfKeyExists(key);
                Fs.Mkdir(snapshots, id, 0x1ED);
                created = true;
                using var directory = Fs.OpenDirectory(snapshots, id);
                Fs.Symlink("../" + parentId, directory, ParentName);
            }

            using (var directory = Fs.OpenDirectory(snapshots, id))
            {
                Fs.WriteFileAtomic(directory, KeyName, System.Text.Encoding.UTF8.GetBytes(key.Value));
                Fs.WriteFileAtomic(directory, UsedName, []);
                Fs.Fsync(directory);
            }

            Touch(snapshots, parentId);
            Fs.Fsync(snapshots);
            PublishName(_store.Layout.Views, key, id, cancellationToken);
        }
        catch
        {
            if (created)
            {
                RemoveDirectory(id);
            }

            lease.ReleaseSnapshot(id);
            throw;
        }

        return new ValueTask<ViewSnapshot>(new ViewSnapshot(_store, key, id, parent, lease));
    }

    /// <summary>
    /// Reopens an existing active snapshot (for example one kept with <see cref="ActiveSnapshot.Release"/>
    /// and protected by a reference) and adds it to <paramref name="lease"/>.
    /// </summary>
    public ValueTask<ActiveSnapshot> OpenActiveAsync(SnapshotKey key, Lease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.ThrowIfInvalid(_store);
        using var guard = _store.EnterShared(cancellationToken);
        using var names = LockNames(cancellationToken);
        var id = TryResolve(_store.Layout.Active, key) ?? throw new StorageException(StorageErrorCodes.NotFound, $"active snapshot '{key}' does not exist");
        lease.ProtectSnapshot(id);
        var parentId = ReadParentId(id);
        var parent = parentId is null ? null : ReadKey(parentId);
        var snapshot = new ActiveSnapshot(_store, key, id, parent, lease);
        snapshot.Release();
        return new ValueTask<ActiveSnapshot>(snapshot);
    }

    /// <summary>Returns snapshot metadata, or <see langword="null"/> when <paramref name="key"/> does not exist.</summary>
    public ValueTask<SnapshotInfo?> StatAsync(SnapshotKey key, CancellationToken cancellationToken = default)
    {
        using var guard = _store.EnterShared(cancellationToken);
        using var names = LockNames(cancellationToken);
        return ValueTask.FromResult(ReadInfo(key));
    }

    internal string? ReadOciUnpackProvenance(SnapshotKey key, CancellationToken cancellationToken)
    {
        using var guard = _store.EnterShared(cancellationToken);
        var id = ResolveCommitted(key);
        using var directory = Fs.OpenDirectory(_store.Layout.Snapshots, id);
        return Fs.TryReadSmallFile(directory, OciUnpackProvenanceName, out var provenance, noFollow: true)
            ? provenance
            : null;
    }

    /// <summary>Lists all snapshots.</summary>
    public async IAsyncEnumerable<SnapshotInfo> ListAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<SnapshotInfo> result = [];
        using (_store.EnterShared(cancellationToken))
        using (LockNames(cancellationToken))
        {
            foreach (var (kind, key, _) in EnumerateNames())
            {
                if (ReadInfo(key, kind) is { } info)
                {
                    result.Add(info);
                }
            }
        }

        foreach (var info in result)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return info;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>Adds an existing committed snapshot to <paramref name="lease"/> and records its use.</summary>
    /// <returns><see langword="false"/> when no committed snapshot has <paramref name="key"/>.</returns>
    public ValueTask<bool> TryProtectAsync(SnapshotKey key, Lease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.ThrowIfInvalid(_store);
        using var guard = _store.EnterShared(cancellationToken);
        using var names = LockNames(cancellationToken);
        var id = TryResolve(_store.Layout.Committed, key);
        if (id is null)
        {
            return ValueTask.FromResult(false);
        }

        lease.ProtectSnapshot(id);
        Touch(_store.Layout.Snapshots, id);
        return ValueTask.FromResult(true);
    }

    /// <summary>
    /// Opens a separately leased, bounded reader for a committed snapshot with
    /// enforced immutability. Keep the store open for the entire reader lifetime.
    /// </summary>
    public async ValueTask<SnapshotReader> OpenReaderAsync(SnapshotKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_store.Backend.Format is not (TreeFormat.Full or TreeFormat.Delta) ||
            !_store.Backend.Supports(StorageCapabilities.EnforcedImmutability))
        {
            throw new StorageException(StorageErrorCodes.Unsupported, "snapshot reading requires an immutable supported backend");
        }

        var lease = await _store.AcquireLeaseAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var protectedSnapshot = await TryProtectAsync(key, lease, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!protectedSnapshot)
            {
                throw new StorageException(StorageErrorCodes.NotFound, "the committed snapshot does not exist");
            }

            using var guard = _store.EnterShared(cancellationToken);
            var id = ResolveCommitted(key);
            var delta = _store.Backend.Format == TreeFormat.Delta;
            var roots = new List<Fd>();
            try
            {
                var ids = delta ? ChainIds(id) : [id];
                foreach (var current in ids)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    roots.Add(Fs.OpenDirectory(_store.Layout.Snapshots, current + "/" + StorageBackend.DataName));
                }

                cancellationToken.ThrowIfCancellationRequested();
                return new SnapshotReader(_store, lease, key, ids, roots, delta);
            }
            catch
            {
                foreach (var root in roots)
                {
                    root.Dispose();
                }
                throw;
            }
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Removes a snapshot. Fails with <c>MS-STORAGE-0006</c> while it has children, is referenced,
    /// or is protected by a live lease other than <paramref name="ownerLease"/>.
    /// </summary>
    public ValueTask RemoveAsync(SnapshotKey key, Lease? ownerLease = null, CancellationToken cancellationToken = default)
    {
        using var guard = _store.EnterShared(cancellationToken);
        RemoveCore(key, ownerLease, cancellationToken);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Opens the changes that active or committed snapshot <paramref name="key"/> makes to its parent (all
    /// content when it has none). Used to export layers; do not write the snapshot while reading.
    /// </summary>
    public ValueTask<SnapshotDiff> OpenDiffAsync(SnapshotKey key, CancellationToken cancellationToken = default)
    {
        using var guard = _store.EnterShared(cancellationToken);
        using var names = LockNames(cancellationToken);
        var id = TryResolve(_store.Layout.Active, key) ?? TryResolve(_store.Layout.Committed, key) ??
            throw new StorageException(StorageErrorCodes.NotFound, $"active or committed snapshot '{key}' does not exist");
        return new ValueTask<SnapshotDiff>(SnapshotDiff.Open(_store, id));
    }

    internal void RemoveCore(SnapshotKey key, Lease? ownerLease, CancellationToken cancellationToken)
    {
        string id;
        Fd namesDirectory;
        using (var names = LockNames(cancellationToken))
        {
            (namesDirectory, id) = FindName(key) ?? throw new StorageException(StorageErrorCodes.NotFound, $"snapshot '{key}' does not exist");
            if (HasChildren(id))
            {
                throw new StorageException(StorageErrorCodes.InUse, $"snapshot '{key}' has children");
            }

            if (_store.References.ReferencesSnapshot(key))
            {
                throw new StorageException(StorageErrorCodes.InUse, $"snapshot '{key}' is referenced");
            }

            var (leased, _) = Lease.ReadLive(_store.Layout, removeDead: false, onDead: null);
            if (leased.Contains(id) && !(ownerLease?.ProtectsSnapshot(id) == true && OnlyOwnerLeases(id, ownerLease)))
            {
                throw new StorageException(StorageErrorCodes.InUse, $"snapshot '{key}' is protected by a lease");
            }

            _ = Fs.TryUnlink(namesDirectory, key.Encode());
            Fs.Fsync(namesDirectory);
        }

        ownerLease?.ReleaseSnapshot(id);
        RemoveDirectory(id);
    }

    internal long Commit(ActiveSnapshot snapshot, SnapshotKey key, CancellationToken cancellationToken)
    {
        var snapshots = _store.Layout.Snapshots;
        using var names = LockNames(cancellationToken);
        if (key != snapshot.Key)
        {
            ThrowIfKeyExists(key);
        }

        using var directory = Fs.OpenDirectory(snapshots, snapshot.Id);
        using (var data = Fs.OpenDirectory(directory, StorageBackend.DataName))
        {
            if (LibC.Syncfs(data.Value) != 0)
            {
                throw Fs.LastError("syncfs", snapshot.Key.Value);
            }
        }

        snapshot.MarkCommitUncertain();
        var renamed = false;
        long size;
        try
        {
            _store.BackendImplementation.Commit(directory);
            CommitTestHook?.Invoke(CommitPhase.BeforeMetadataWrite);
            size = _store.BackendImplementation.GetUsage(directory);
            Fs.WriteFileAtomic(directory, SizeName, System.Text.Encoding.ASCII.GetBytes(size.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Fs.WriteFileAtomic(directory, KeyName, System.Text.Encoding.UTF8.GetBytes(key.Value));
            Fs.WriteFileAtomic(directory, UsedName, []);
            Fs.Fsync(directory);

            Fs.Rename(_store.Layout.Active, snapshot.Key.Encode(), _store.Layout.Committed, key.Encode(), LibC.RenameNoReplace);
            renamed = true;
            CommitTestHook?.Invoke(CommitPhase.BeforeActiveSync);
            Fs.Fsync(_store.Layout.Active);
            CommitTestHook?.Invoke(CommitPhase.BeforeCommittedSync);
            Fs.Fsync(_store.Layout.Committed);
        }
        catch (StorageException publicationFailure)
        {
            try
            {
                if (renamed)
                {
                    CommitTestHook?.Invoke(CommitPhase.BeforeRollbackRename);
                    Fs.Rename(_store.Layout.Committed, key.Encode(), _store.Layout.Active, snapshot.Key.Encode(), LibC.RenameNoReplace);
                }

                CommitTestHook?.Invoke(CommitPhase.BeforeRollbackSync);
                Fs.WriteFileAtomic(directory, KeyName, System.Text.Encoding.UTF8.GetBytes(snapshot.Key.Value));
                Fs.Fsync(directory);
                Fs.Fsync(_store.Layout.Active);
                Fs.Fsync(_store.Layout.Committed);
                _store.BackendImplementation.RollbackCommit(directory);
                using var data = Fs.OpenDirectory(directory, StorageBackend.DataName);
                if (LibC.Syncfs(data.Value) != 0)
                {
                    throw Fs.LastError("syncfs", snapshot.Key.Value);
                }

                snapshot.MarkCommitRolledBack();
            }
            catch (StorageException rollbackFailure)
            {
                throw new StorageException(StorageErrorCodes.IoFailed,
                    $"commit of snapshot '{key}' failed and rollback could not be verified; publication is uncertain",
                    innerException: new AggregateException(publicationFailure, rollbackFailure));
            }

            throw;
        }

        snapshot.MarkCommitted();
        return size;
    }

    internal void RemoveOwned(SnapshotKind kind, SnapshotKey key, string id, Lease lease)
    {
        var namesDirectory = kind == SnapshotKind.View ? _store.Layout.Views : _store.Layout.Active;
        using (LockNames(CancellationToken.None))
        {
            if (TryResolve(namesDirectory, key) == id)
            {
                _ = Fs.TryUnlink(namesDirectory, key.Encode());
                Fs.Fsync(namesDirectory);
            }
        }

        lease.ReleaseSnapshot(id);
        RemoveDirectory(id);
    }

    internal string ResolveCommitted(SnapshotKey key) =>
        TryResolve(_store.Layout.Committed, key) ?? throw new StorageException(StorageErrorCodes.NotFound, $"committed snapshot '{key}' does not exist");

    internal static string? TryResolve(Fd namesDirectory, SnapshotKey key)
    {
        if (!Fs.TryReadLink(namesDirectory, key.Encode(), out var target))
        {
            return null;
        }

        const string Prefix = "../../snapshots/";
        return target.StartsWith(Prefix, StringComparison.Ordinal) && IsId(target[Prefix.Length..]) ? target[Prefix.Length..] : null;
    }

    internal string? ResolveAny(SnapshotKey key) => FindName(key)?.Id;

    /// <summary>Returns the snapshot and its ancestors, nearest first.</summary>
    internal List<string> ChainIds(string id)
    {
        var chain = new List<string>();
        var current = (string?)id;
        while (current is not null)
        {
            if (chain.Count > 8192 || chain.Contains(current))
            {
                throw new StorageException(StorageErrorCodes.EntryDiscarded, $"snapshot {current} has a corrupt parent chain");
            }

            chain.Add(current);
            current = ReadParentId(current);
        }

        return chain;
    }

    private string? ReadParentLink(string id)
    {
        using var directory = Fs.TryOpenDirectory(_store.Layout.Snapshots, id);
        return directory != null && Fs.TryReadLink(directory, ParentName, out var target) ? target : null;
    }

    internal string? ReadParentId(string id)
    {
        using var directory = Fs.OpenDirectory(_store.Layout.Snapshots, id);
        if (!Fs.TryReadLink(directory, ParentName, out var target))
        {
            return null;
        }

        return target.StartsWith("../", StringComparison.Ordinal) && IsId(target[3..])
            ? target[3..]
            : throw new StorageException(StorageErrorCodes.EntryDiscarded, $"snapshot {id} has an invalid parent link");
    }

    internal SnapshotKey? ReadKey(string id)
    {
        using var directory = Fs.OpenDirectory(_store.Layout.Snapshots, id);
        return Fs.TryReadSmallFile(directory, KeyName, out var text) && SnapshotKey.TryCreate(text, out var key) ? key : null;
    }

    internal IEnumerable<(SnapshotKind Kind, SnapshotKey Key, string Id)> EnumerateNames()
    {
        foreach (var (kind, directory) in new[] { (SnapshotKind.Active, _store.Layout.Active), (SnapshotKind.Committed, _store.Layout.Committed), (SnapshotKind.View, _store.Layout.Views) })
        {
            foreach (var (name, _) in Fs.ReadDirectory(directory))
            {
                if (SnapshotKey.TryDecode(name, out var key) && TryResolve(directory, key) is { } id)
                {
                    yield return (kind, key, id);
                }
            }
        }
    }

    internal long MeasureAll(CancellationToken cancellationToken)
    {
        long total = 0;
        foreach (var (name, _) in Fs.ReadDirectory(_store.Layout.Snapshots))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsId(name))
            {
                total += CachedSize(name) ?? 0;
            }
        }

        return total;
    }

    internal long? CachedSize(string id)
    {
        using var directory = Fs.OpenDirectory(_store.Layout.Snapshots, id);
        return Fs.TryReadSmallFile(directory, SizeName, out var text) &&
            long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size)
            ? size
            : null;
    }

    internal long? ReadQuota(string id)
    {
        using var directory = Fs.OpenDirectory(_store.Layout.Snapshots, id);
        return Fs.TryReadSmallFile(directory, QuotaName, out var text) &&
            long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size)
            ? size
            : null;
    }

    internal DateTimeOffset LastUsed(string id) =>
        Fs.TryLstat(_store.Layout.Snapshots, id + "/" + UsedName, out var stat)
            ? DateTimeOffset.FromUnixTimeSeconds(stat.ModifySeconds).AddTicks(stat.ModifyNanoseconds / 100)
            : DateTimeOffset.UnixEpoch;

    internal void RemoveDirectory(string id)
    {
        try
        {
            _store.BackendImplementation.Remove(_store.Layout.Snapshots, id, CancellationToken.None);
        }
        catch (StorageException exception)
        {
            StorageLog.EntryDiscarded(_store.Logger, "snapshots/" + id, exception.Message);
        }
    }

    internal bool HasChildren(string id)
    {
        foreach (var (name, _) in Fs.ReadDirectory(_store.Layout.Snapshots))
        {
            if (!IsId(name) || name == id)
            {
                continue;
            }

            if (ReadParentLink(name) == "../" + id)
            {
                return true;
            }
        }

        return false;
    }

    internal SnapshotChain BuildChain(string id, bool includeSelf)
    {
        var ids = ChainIds(id);
        var entries = new List<SnapshotChainEntry>(ids.Count);
        for (var i = includeSelf ? 0 : 1; i < ids.Count; i++)
        {
            entries.Add(new SnapshotChainEntry(ids[i], _store.DataPath(ids[i]), i == 0 ? _store.WorkPath(ids[i]) : null));
        }

        return new SnapshotChain(entries);
    }

    internal static bool IsId(string value) =>
        value.Length == 32 && value.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    internal static void Touch(Fd snapshots, string id) => Fs.TouchModified(snapshots, id + "/" + UsedName);

    internal NamesLock LockNames(CancellationToken cancellationToken)
    {
        var fd = Fs.Open(_store.Layout.Names, ".lock", LibC.OReadWrite | LibC.OCreate, 0x180);
        try
        {
            Fs.Lock(fd, LibC.LockExclusive, cancellationToken);
            return new NamesLock(fd);
        }
        catch
        {
            fd.Dispose();
            throw;
        }
    }

    private SnapshotInfo? ReadInfo(SnapshotKey key, SnapshotKind? knownKind = null)
    {
        SnapshotKind kind;
        string id;
        if (knownKind is { } k)
        {
            var directory = k switch
            {
                SnapshotKind.Active => _store.Layout.Active,
                SnapshotKind.Committed => _store.Layout.Committed,
                SnapshotKind.View => _store.Layout.Views,
                SnapshotKind.None => throw new ArgumentOutOfRangeException(nameof(knownKind)),
                _ => throw new ArgumentOutOfRangeException(nameof(knownKind)),
            };
            if (TryResolve(directory, key) is not { } found)
            {
                return null;
            }

            (kind, id) = (k, found);
        }
        else if (FindName(key) is { } name)
        {
            id = name.Id;
            kind = name.Directory == _store.Layout.Active ? SnapshotKind.Active : name.Directory == _store.Layout.Committed ? SnapshotKind.Committed : SnapshotKind.View;
        }
        else
        {
            return null;
        }

        try
        {
            var parentId = ReadParentId(id);
            return new SnapshotInfo(key, kind, parentId is null ? null : ReadKey(parentId), LastUsed(id), kind == SnapshotKind.Committed ? CachedSize(id) : null);
        }
        catch (StorageException exception) when (exception.Code == StorageErrorCodes.NotFound || exception.ErrorNumber == LibC.Enoent)
        {
            return null;
        }
    }

    private (Fd Directory, string Id)? FindName(SnapshotKey key)
    {
        foreach (var directory in new[] { _store.Layout.Active, _store.Layout.Committed, _store.Layout.Views })
        {
            if (TryResolve(directory, key) is { } id)
            {
                return (directory, id);
            }
        }

        return null;
    }

    private void ThrowIfKeyExists(SnapshotKey key)
    {
        foreach (var directory in new[] { _store.Layout.Active, _store.Layout.Committed, _store.Layout.Views })
        {
            if (Fs.TryLstat(directory, key.Encode(), out _))
            {
                throw new StorageException(StorageErrorCodes.AlreadyExists, $"snapshot '{key}' already exists");
            }
        }
    }

    private void PublishName(Fd directory, SnapshotKey key, string id, CancellationToken cancellationToken)
    {
        using var names = LockNames(cancellationToken);
        ThrowIfKeyExists(key);
        var temp = Fs.TempName();
        Fs.Symlink("../../snapshots/" + id, directory, temp);
        try
        {
            Fs.Rename(directory, temp, directory, key.Encode(), LibC.RenameNoReplace);
        }
        catch
        {
            _ = Fs.TryUnlink(directory, temp);
            throw;
        }

        Fs.Fsync(directory);
    }

    private bool OnlyOwnerLeases(string id, Lease ownerLease)
    {
        foreach (var (name, _) in Fs.ReadDirectory(_store.Layout.Leases))
        {
            if (name == ownerLease.Id || name.StartsWith(".tmp-", StringComparison.Ordinal))
            {
                continue;
            }

            if (!Fs.TryLstat(_store.Layout.Leases, name + "/snapshot:" + id, out _))
            {
                continue;
            }

            if (Lease.IsHeld(_store.Layout.Leases, name))
            {
                return false;
            }
        }

        return true;
    }

    internal sealed class NamesLock(Fd fd) : IDisposable
    {
        public void Dispose() => fd.Dispose();
    }
}

/// <summary>
/// A writable snapshot owned by the caller. Disposing it without <see cref="CommitAsync"/> or
/// <see cref="Release"/> removes it.
/// </summary>
public sealed class ActiveSnapshot : IAsyncDisposable
{
    private const int Active = 0;
    private const int Committed = 1;
    private const int Released = 2;
    private const int Disposed = 3;
    private const int CommitUncertain = 4;
    private const int CommitRolledBackOwned = 5;
    private const int CommitRolledBackRetained = 6;
    private int _state;
    private bool _removeAfterRollback;

    internal ActiveSnapshot(StorageStore store, SnapshotKey key, string id, SnapshotKey? parent, Lease lease)
    {
        Store = store;
        Lease = lease;
        Key = key;
        Id = id;
        Parent = parent;
    }

    /// <summary>The snapshot key.</summary>
    public SnapshotKey Key { get; }

    /// <summary>The committed parent, if any.</summary>
    public SnapshotKey? Parent { get; }

    /// <summary>The backend tree format; <see cref="TreeFormat.Delta"/> trees contain only this snapshot's changes.</summary>
    public TreeFormat Format => Store.Backend.Format;

    internal string Id { get; }

    internal StorageStore Store { get; }

    internal Lease Lease { get; }

    /// <summary>
    /// Opens the snapshot's own data directory. For <see cref="TreeFormat.Delta"/> stores this is only the
    /// upper layer: prefer <see cref="OpenWriter"/>, which applies layer semantics correctly.
    /// </summary>
    public Microsoft.Win32.SafeHandles.SafeFileHandle OpenRoot()
    {
        ThrowIfNotActive();
        return Fs.OpenHandle(Store.Layout.Snapshots, Id + "/" + StorageBackend.DataName, LibC.OReadOnly | LibC.ODirectory);
    }

    /// <summary>Opens a writer that applies layer changes (files, links, whiteouts, opaque directories) to this snapshot.</summary>
    public SnapshotWriter OpenWriter(SnapshotWriterOptions? options = null)
    {
        ThrowIfNotActive();
        return new SnapshotWriter(this, options ?? SnapshotWriterOptions.Default);
    }

    /// <summary>Opens the changes this snapshot makes to its parent. Do not write the snapshot while reading.</summary>
    public SnapshotDiff OpenDiff()
    {
        ThrowIfNotActive();
        using var guard = Store.EnterShared(CancellationToken.None);
        return SnapshotDiff.Open(Store, Id);
    }

    /// <summary>Returns a plan that mounts this snapshot writable (unless <see cref="MountPlanOptions.ReadOnly"/>).</summary>
    public MountPlan GetMountPlan(MountPlanOptions? options = null)
    {
        ThrowIfNotActive();
        Store.ThrowIfPathPlanUnavailable();
        using var guard = Store.EnterShared(CancellationToken.None);
        return Store.BackendImplementation.GetMountPlan(Store.Snapshots.BuildChain(Id, includeSelf: true), writable: true, options ?? MountPlanOptions.Default);
    }

    /// <summary>
    /// Pins the active snapshot's mount directories beneath the open store. The snapshot and
    /// its lease must outlive the returned plan and any sandbox using it.
    /// </summary>
    public PinnedSnapshotMountPlan OpenPinnedMountPlan(MountPlanOptions? options = null)
    {
        ThrowIfNotActive();
        using var guard = Store.EnterShared(CancellationToken.None);
        var chain = Store.Snapshots.BuildChain(Id, includeSelf: true);
        var plan = Store.BackendImplementation.GetMountPlan(chain, writable: true, options ?? MountPlanOptions.Default);
        return PinnedSnapshotMountPlan.Create(Store, chain, plan, writable: true);
    }

    /// <summary>Mounts this snapshot at <paramref name="target"/> (root only). Dispose the result to unmount.</summary>
    public ValueTask<MountedRootFs> MountAsync(string target, MountPlanOptions? options = null, CancellationToken cancellationToken = default) =>
        MountedRootFs.MountAsync(Store, GetMountPlan(options), target, cancellationToken);

    /// <summary>
    /// Commits the snapshot as immutable <paramref name="key"/> (which may equal <see cref="Key"/>). The handle
    /// can no longer be written; the committed snapshot stays protected by the lease until it is released.
    /// A failed commit invalidates the handle if backend commit started. If rollback cannot be verified,
    /// disposal retains the snapshot and the error reports uncertain publication.
    /// </summary>
    public ValueTask<SnapshotInfo> CommitAsync(SnapshotKey key, CancellationToken cancellationToken = default)
    {
        _ = key.Value;
        ThrowIfNotActive();
        using var guard = Store.EnterShared(cancellationToken);
        var size = Store.Snapshots.Commit(this, key, cancellationToken);
        return ValueTask.FromResult(new SnapshotInfo(key, SnapshotKind.Committed, Parent, DateTimeOffset.UtcNow, size));
    }

    /// <summary>
    /// Keeps the snapshot after this handle is disposed. Protect it with a reference
    /// (<see cref="ReferenceStore.SetAsync(ReferenceName, SnapshotKey, CancellationToken)"/>) before releasing the lease,
    /// otherwise garbage collection removes it.
    /// </summary>
    public void Release()
    {
        if (_state == Active)
        {
            _state = Released;
        }
    }

    /// <summary>Returns the snapshot's own byte usage and quota.</summary>
    public ValueTask<SnapshotUsage> GetUsageAsync(CancellationToken cancellationToken = default)
    {
        using var guard = Store.EnterShared(cancellationToken);
        using var directory = Fs.OpenDirectory(Store.Layout.Snapshots, Id);
        return ValueTask.FromResult(new SnapshotUsage(Store.BackendImplementation.GetUsage(directory), Store.Snapshots.ReadQuota(Id)));
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _state, Disposed) is Active or CommitRolledBackOwned)
        {
            using var guard = Store.EnterShared(CancellationToken.None);
            Store.Snapshots.RemoveOwned(SnapshotKind.Active, Key, Id, Lease);
        }

        return ValueTask.CompletedTask;
    }

    internal Fd OpenData() => Fs.OpenDirectory(Store.Layout.Snapshots, Id + "/" + StorageBackend.DataName);

    internal void MarkCommitUncertain()
    {
        _removeAfterRollback = _state == Active;
        _state = CommitUncertain;
    }

    internal void MarkCommitRolledBack() =>
        _state = _removeAfterRollback ? CommitRolledBackOwned : CommitRolledBackRetained;

    internal void MarkCommitted() => _state = Committed;

    internal void ThrowIfNotActive()
    {
        if (_state == Committed)
        {
            throw new InvalidOperationException("The snapshot was committed.");
        }

        if (_state is CommitUncertain or CommitRolledBackOwned or CommitRolledBackRetained)
        {
            throw new InvalidOperationException("The snapshot cannot be used after a failed commit.");
        }

        ObjectDisposedException.ThrowIf(_state == Disposed, this);
    }
}

/// <summary>A read-only view of a committed snapshot. Disposing it removes the view.</summary>
public sealed class ViewSnapshot : IAsyncDisposable
{
    private readonly StorageStore _store;
    private readonly Lease _lease;
    private int _disposed;

    internal ViewSnapshot(StorageStore store, SnapshotKey key, string id, SnapshotKey parent, Lease lease)
    {
        _store = store;
        _lease = lease;
        Key = key;
        Id = id;
        Parent = parent;
    }

    /// <summary>The view key.</summary>
    public SnapshotKey Key { get; }

    /// <summary>The viewed committed snapshot.</summary>
    public SnapshotKey Parent { get; }

    internal string Id { get; }

    /// <summary>Returns a read-only mount plan.</summary>
    public MountPlan GetMountPlan(MountPlanOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        _store.ThrowIfPathPlanUnavailable();
        using var guard = _store.EnterShared(CancellationToken.None);
        return _store.BackendImplementation.GetMountPlan(_store.Snapshots.BuildChain(Id, includeSelf: false), writable: false, (options ?? MountPlanOptions.Default) with { ReadOnly = true });
    }

    /// <summary>
    /// Pins the committed view's mount directories beneath the open store. The view and
    /// its lease must outlive the returned plan and any sandbox using it.
    /// </summary>
    public PinnedSnapshotMountPlan OpenPinnedMountPlan(MountPlanOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        using var guard = _store.EnterShared(CancellationToken.None);
        var chain = _store.Snapshots.BuildChain(Id, includeSelf: false);
        var plan = _store.BackendImplementation.GetMountPlan(
            chain, writable: false, (options ?? MountPlanOptions.Default) with { ReadOnly = true });
        return PinnedSnapshotMountPlan.Create(_store, chain, plan, writable: false);
    }

    /// <summary>Mounts the view read-only at <paramref name="target"/> (root only). Dispose the result to unmount.</summary>
    public ValueTask<MountedRootFs> MountAsync(string target, MountPlanOptions? options = null, CancellationToken cancellationToken = default) =>
        MountedRootFs.MountAsync(_store, GetMountPlan(options), target, cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            using var guard = _store.EnterShared(CancellationToken.None);
            _store.Snapshots.RemoveOwned(SnapshotKind.View, Key, Id, _lease);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>A mounted snapshot root filesystem; disposing it detaches the mount.</summary>
public sealed class MountedRootFs : IAsyncDisposable
{
    private int _disposed;

    private MountedRootFs(string target, MountPlan plan)
    {
        Target = target;
        Plan = plan;
    }

    /// <summary>The mount point.</summary>
    public string Target { get; }

    /// <summary>The mounted plan.</summary>
    public MountPlan Plan { get; }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && LibC.Umount2(Target, LibC.MountDetach) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is not (LibC.Einval or LibC.Enoent))
            {
                throw Fs.Error("umount", Target, errno, StorageErrorCodes.MountFailed);
            }
        }

        return ValueTask.CompletedTask;
    }

    internal static ValueTask<MountedRootFs> MountAsync(StorageStore store, MountPlan plan, string target, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        if (!Path.IsPathFullyQualified(target))
        {
            throw new ArgumentException("The mount target must be absolute.", nameof(target));
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (store.IsRootless)
        {
            throw new StorageException(StorageErrorCodes.Unsupported, "convenience mounts require StorageIdentity.Root; apply the mount plan in a sandbox instead");
        }

        Mounter.Mount(plan, target);
        return new ValueTask<MountedRootFs>(new MountedRootFs(target, plan));
    }
}
