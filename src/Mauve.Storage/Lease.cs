using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage;

/// <summary>
/// Protects snapshots and blobs from garbage collection while held. A lease is a directory with a
/// <c>flock</c>-held lock file: it is released by <see cref="DisposeAsync"/> or when the owning process exits.
/// </summary>
public sealed class Lease : IAsyncDisposable
{
    private const string LockName = "lock";
    private readonly Fd _directory;
    private readonly Fd _lockFile;
    private readonly Lock _gate = new();
    private int _disposed;

    private Lease(StorageStore store, string id, Fd directory, Fd lockFile)
    {
        Store = store;
        _directory = directory;
        _lockFile = lockFile;
        Id = id;
    }

    /// <summary>The lease identifier.</summary>
    public string Id { get; }

    internal StorageStore Store { get; }

    /// <summary>Releases the lease; protected content becomes collectable unless otherwise rooted.</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                TreeRemover.Remove(Store.Layout.Leases, Id, CancellationToken.None);
            }
            catch (StorageException)
            {
                // A dead lease directory is removed by the next collection.
            }

            _directory.Dispose();
            _lockFile.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    internal static Lease Create(StorageStore store)
    {
        var id = Fs.RandomId();
        var temp = Fs.TempName();
        var leases = store.Layout.Leases;
        Fs.Mkdir(leases, temp, 0x1C0);
        Fd? directory = null;
        Fd? lockFile = null;
        try
        {
            directory = Fs.OpenDirectory(leases, temp);
            lockFile = Fs.Open(directory, LockName, LibC.OReadWrite | LibC.OCreate | LibC.OExclusive, 0x180);
            if (!Fs.TryLock(lockFile, LibC.LockExclusive))
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "a new lease lock was already held");
            }

            Fs.Rename(leases, temp, leases, id, LibC.RenameNoReplace);
            return new Lease(store, id, directory, lockFile);
        }
        catch
        {
            directory?.Dispose();
            lockFile?.Dispose();
            TreeRemover.Remove(leases, temp, CancellationToken.None);
            throw;
        }
    }

    internal void ProtectSnapshot(string snapshotId) => Add("snapshot:" + snapshotId);

    internal void ProtectBlob(Digest digest) => Add("blob:" + digest);

    internal void ReleaseSnapshot(string snapshotId)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _ = Fs.TryUnlink(_directory, "snapshot:" + snapshotId);
            }
        }
    }

    internal bool ProtectsSnapshot(string snapshotId) => Volatile.Read(ref _disposed) == 0 && Fs.TryLstat(_directory, "snapshot:" + snapshotId, out _);

    internal void ThrowIfInvalid(StorageStore owner)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!ReferenceEquals(owner, Store))
        {
            throw new ArgumentException("The lease belongs to a different store.");
        }
    }

    private void Add(string entry)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (LibC.MknodAt(_directory.Value, entry, LibC.SIfReg | 0x180, 0) != 0)
            {
                var errno = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
                if (errno != LibC.Eexist)
                {
                    throw Fs.Error("lease", entry, errno);
                }
            }
        }
    }

    /// <summary>Reads the protected entries of every live lease; dead leases are removed when <paramref name="removeDead"/> is set.</summary>
    internal static (HashSet<string> Snapshots, HashSet<string> Blobs) ReadLive(
        StoreLayout layout, bool removeDead, Action<string>? onDead, int maximumEntries = int.MaxValue)
    {
        var snapshots = new HashSet<string>(StringComparer.Ordinal);
        var blobs = new HashSet<string>(StringComparer.Ordinal);
        var leases = Fs.ReadDirectory(layout.Leases, maximumEntries);
        var remaining = maximumEntries - leases.Count;
        foreach (var (name, _) in leases)
        {
            if (name.StartsWith(".tmp-", StringComparison.Ordinal))
            {
                continue;
            }

            if (!ReadIfLive(layout.Leases, name, snapshots, blobs, ref remaining) && removeDead)
            {
                onDead?.Invoke(name);
            }
        }

        return (snapshots, blobs);
    }

    /// <summary>Adds the entries of lease <paramref name="name"/>; returns <see langword="false"/> when the lease is dead.</summary>
    private static bool ReadIfLive(Fd leases, string name, HashSet<string> snapshots, HashSet<string> blobs, ref int remaining)
    {
        using var directory = Fs.TryOpenDirectory(leases, name);
        if (directory is null)
        {
            return true;
        }

        if (!IsHeld(directory))
        {
            return false;
        }

        var entries = Fs.ReadDirectory(directory, remaining);
        remaining -= entries.Count;
        foreach (var (entry, _) in entries)
        {
            if (entry.StartsWith("snapshot:", StringComparison.Ordinal))
            {
                _ = snapshots.Add(entry["snapshot:".Length..]);
            }
            else if (entry.StartsWith("blob:", StringComparison.Ordinal))
            {
                _ = blobs.Add(entry["blob:".Length..]);
            }
        }

        return true;
    }

    /// <summary>Returns whether a live process still holds lease <paramref name="name"/>.</summary>
    internal static bool IsHeld(Fd leases, string name)
    {
        using var directory = Fs.TryOpenDirectory(leases, name);
        return directory != null && IsHeld(directory);
    }

    private static bool IsHeld(Fd directory)
    {
        using var lockFile = Fs.TryOpen(directory, LockName, LibC.OReadWrite, 0, out _);
        return lockFile is not null && !Fs.TryLock(lockFile, LibC.LockExclusive | LibC.LockNonBlocking);
    }
}
