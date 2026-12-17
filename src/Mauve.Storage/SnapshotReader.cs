using Mauve.Storage.Interop;
using Mauve.Storage.Trees;
using Microsoft.Win32.SafeHandles;

namespace Mauve.Storage;

/// <summary>Metadata of an entry in a committed snapshot.</summary>
public sealed record SnapshotReadEntry(
    SnapshotEntryType Type, long Size, uint Mode, uint UserId, uint GroupId, string? LinkTarget)
{
    /// <summary>The entry's last-modified time.</summary>
    public DateTimeOffset ModifiedTime { get; init; } = DateTimeOffset.UnixEpoch;
}

/// <summary>
/// Bounded, contained reads from a committed snapshot. The store must
/// remain open until this reader is disposed. The reader owns a separate lease.
/// </summary>
public sealed class SnapshotReader : IAsyncDisposable
{
    private readonly StorageStore _store;
    private readonly Lease _lease;
    private readonly SnapshotKey _key;
    private readonly IReadOnlyList<string> _ids;
    private readonly IReadOnlyList<Fd> _roots;
    private readonly ContainedLayeredTreeReader? _layered;
    private readonly Lock _gate = new();
    private bool _disposed;
    private bool _copying;

    internal SnapshotReader(
        StorageStore store, Lease lease, SnapshotKey key, IReadOnlyList<string> ids, IReadOnlyList<Fd> roots, bool delta)
    {
        _store = store;
        _lease = lease;
        _key = key;
        _ids = ids;
        _roots = roots;
        _layered = delta ? new ContainedLayeredTreeReader(roots,
            store.IsRootless ? "user.overlay.opaque" : "trusted.overlay.opaque") : null;
    }

    /// <summary>Checks that the reader's committed name and data roots remain linked to the opened store.</summary>
    /// <remarks>
    /// Path-opened stores also check their canonical external root pathname; descriptor-rooted
    /// stores do not treat their pathname label as authority. This point-in-time identity check
    /// does not freeze content or protect against uncoordinated store mutation. The caller must
    /// retain the reader and prevent such mutation throughout its use.
    /// </remarks>
    public void VerifyPinnedRoots(CancellationToken cancellationToken = default) =>
        VerifyPinnedRootsCore(null, cancellationToken);

    /// <summary>Also checks that a read-only mount plan pins the same ordered data roots as this reader.</summary>
    public void VerifyPinnedRoots(PinnedSnapshotMountPlan mount, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mount);
        VerifyPinnedRootsCore(mount, cancellationToken);
    }

    private void VerifyPinnedRootsCore(PinnedSnapshotMountPlan? mount, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var guard = _store.EnterShared(cancellationToken);
                _store.VerifyRootPath(cancellationToken);
                var layout = _store.Layout;
                RequireLinked(layout.Root, "snapshots", layout.Snapshots);
                RequireLinked(layout.Root, "names", layout.Names);
                RequireLinked(layout.Names, "committed", layout.Committed);
                var id = _store.Snapshots.ResolveCommitted(_key);
                var ids = _layered is null ? [id] : _store.Snapshots.ChainIds(id);
                if (!ids.SequenceEqual(_ids, StringComparer.Ordinal))
                {
                    throw InvalidPin();
                }

                for (var index = 0; index < _ids.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RequireLinked(layout.Snapshots, _ids[index] + "/" + StorageBackend.DataName, _roots[index]);
                }

                mount?.RequireMatchingRoots(_roots, _store.BackendImplementation);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (StorageException exception) when (exception.Code != StorageErrorCodes.LayerRejected)
            {
                throw new StorageException(StorageErrorCodes.LayerRejected,
                    "the committed snapshot pin could not be verified", innerException: exception);
            }
        }

        void RequireLinked(Fd parent, string path, Fd pinned)
        {
            using var linked = Fs.OpenDirectory(parent, path);
            if (!_store.BackendImplementation.SameDirectory(linked, pinned))
            {
                throw InvalidPin();
            }
        }

        static StorageException InvalidPin()
        {
            return new StorageException(StorageErrorCodes.LayerRejected, "the committed snapshot pin no longer matches the store");
        }
    }

    /// <summary>Returns metadata without following the final symlink, or null if absent.</summary>
    public SnapshotReadEntry? Stat(string relativePath)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var result = _layered is null
                ? ContainedTreeReader.Stat(_roots[0], relativePath)
                : _layered.Stat(relativePath);
            return ToEntry(result);
        }
    }

    /// <summary>Returns final-entry metadata without following any symbolic link.</summary>
    public SnapshotReadEntry? StatNoLinks(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_layered is not null)
            {
                throw new StorageException(StorageErrorCodes.Unsupported, "no-link inspection of a delta-tree snapshot is not supported");
            }

            return ToEntry(ContainedTreeReader.StatNoLinks(_roots[0], relativePath));
        }
    }

    /// <summary>Inspects a merged snapshot without following symbolic links in parent components.</summary>
    public SnapshotReadEntry? StatMergedNoLinks(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        lock (_gate)
        {
            ThrowIfDisposed();
            return ToEntry(_layered is null
                ? ContainedTreeReader.StatNoLinks(_roots[0], relativePath)
                : _layered.StatNoLinks(relativePath));
        }
    }

    /// <summary>Reads a regular file, following symlinks only inside the snapshot.</summary>
    public byte[] ReadFile(string relativePath, int maximumBytes)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return _layered is null
                ? ContainedTreeReader.ReadFile(_roots[0], relativePath, maximumBytes)
                : _layered.ReadFile(relativePath, maximumBytes);
        }
    }

    /// <summary>Lists the immediate children of a directory in ordinal order.</summary>
    public IReadOnlyList<string> List(string relativePath, int maximumEntries)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return _layered is null
                ? ContainedTreeReader.List(_roots[0], relativePath, maximumEntries)
                : _layered.List(relativePath, maximumEntries);
        }
    }

    /// <summary>Lists a directory without following any symbolic link.</summary>
    public IReadOnlyList<string> ListNoLinks(string relativePath, int maximumEntries)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_layered is not null)
            {
                throw new StorageException(StorageErrorCodes.Unsupported, "no-link inspection of a delta-tree snapshot is not supported");
            }

            return ContainedTreeReader.ListNoLinks(_roots[0], relativePath, maximumEntries);
        }
    }

    /// <summary>Lists a merged snapshot directory without following any symbolic link.</summary>
    /// <remarks>The result is an observation, not protection against concurrent store mutation.</remarks>
    public IReadOnlyList<string> ListMergedNoLinks(string relativePath, int maximumEntries)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        lock (_gate)
        {
            ThrowIfDisposed();
            return _layered is null
                ? ContainedTreeReader.ListNoLinks(_roots[0], relativePath, maximumEntries)
                : _layered.ListNoLinks(relativePath, maximumEntries);
        }
    }

    /// <summary>
    /// Pins a regular file in a complete-tree snapshot without following symbolic links.
    /// The returned <c>O_PATH</c> descriptor is for mounting, not reading file bytes.
    /// The caller owns the returned descriptor and must keep this reader and its store
    /// alive until all uses of the descriptor have completed.
    /// </summary>
    public SafeFileHandle OpenFileHandleNoLinks(string relativePath) =>
        OpenEntryHandleNoLinks(relativePath, directory: false);

    /// <summary>
    /// Pins a directory in a complete-tree snapshot without following symbolic links.
    /// The returned <c>O_PATH</c> descriptor is for mounting, not reading directory entries.
    /// The caller owns the returned descriptor and must keep this reader and its store
    /// alive until all uses of the descriptor have completed.
    /// </summary>
    public SafeFileHandle OpenDirectoryHandleNoLinks(string relativePath) =>
        OpenEntryHandleNoLinks(relativePath, directory: true);

    /// <summary>Whether this reader can verify complete-tree entry identities.</summary>
    /// <remarks>Btrfs entry identities can collide across subvolumes and are not supported.</remarks>
    public bool SupportsPinnedEntryVerification
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return _layered is null && Fs.StatFs(_roots[0]).Type != LibC.BtrfsSuperMagic;
            }
        }
    }

    /// <summary>Checks that a pinned file or directory still matches its no-link snapshot path.</summary>
    /// <remarks>This point-in-time comparison does not authenticate content or prevent later mutation.</remarks>
    public void VerifyPinnedEntry(
        string relativePath, SafeFileHandle pinned, SnapshotEntryType type, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(pinned);
        if (type is not (SnapshotEntryType.RegularFile or SnapshotEntryType.Directory))
        {
            throw new ArgumentOutOfRangeException(nameof(type));
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (_layered is not null || Fs.StatFs(_roots[0]).Type == LibC.BtrfsSuperMagic)
            {
                throw new StorageException(StorageErrorCodes.Unsupported, "selected entry identity verification is unavailable");
            }

            try
            {
                using var entry = ContainedTreeReader.OpenPinnedEntryNoLinks(
                    _roots[0], relativePath, type == SnapshotEntryType.Directory);
                if (!ContainedTreeReader.MatchesPinnedEntry(entry, pinned))
                {
                    throw new StorageException(StorageErrorCodes.LayerRejected, "the selected snapshot entry no longer matches its pin");
                }

                cancellationToken.ThrowIfCancellationRequested();
                using var reopened = ContainedTreeReader.OpenPinnedEntryNoLinks(
                    _roots[0], relativePath, type == SnapshotEntryType.Directory);
                if (!ContainedTreeReader.MatchesPinnedEntry(reopened, pinned))
                {
                    throw new StorageException(StorageErrorCodes.LayerRejected, "the selected snapshot entry no longer matches its pin");
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (StorageException exception) when (exception.Code != StorageErrorCodes.LayerRejected)
            {
                throw new StorageException(StorageErrorCodes.LayerRejected,
                    "the selected snapshot entry pin could not be verified", innerException: exception);
            }
        }
    }

    private SafeFileHandle OpenEntryHandleNoLinks(string relativePath, bool directory)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_layered is not null)
            {
                throw new StorageException(StorageErrorCodes.Unsupported, "pinning delta-tree entries is not supported");
            }

            using var entry = ContainedTreeReader.OpenPinnedEntryNoLinks(_roots[0], relativePath, directory);
            return entry.ToSafeFileHandle();
        }
    }

    /// <summary>
    /// Copies a regular file from a complete-tree snapshot without following symbolic links.
    /// The caller must stage and discard the destination on failure or cancellation.
    /// Overlay delta trees are not supported. The destination remains open. Cancellation
    /// is checked between synchronous reads and writes; a blocked stream cannot be interrupted.
    /// </summary>
    public long CopyFileNoLinks(
        string relativePath, Stream destination, long maximumBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(destination);
        Fd root;
        lock (_gate)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (_layered is not null)
            {
                throw new StorageException(StorageErrorCodes.Unsupported, "streaming a delta-tree snapshot is not supported");
            }

            _copying = true;
            root = _roots[0];
        }

        try
        {
            return ContainedTreeReader.CopyFileNoLinks(root, relativePath, destination, maximumBytes, cancellationToken);
        }
        finally
        {
            lock (_gate)
            {
                _copying = false;
            }
        }
    }

    /// <summary>Copies a visible regular file from a merged snapshot without following symbolic links.</summary>
    /// <remarks>The caller must discard partial output on failure or cancellation. The destination remains open.</remarks>
    public long CopyFileMergedNoLinks(
        string relativePath, Stream destination, long maximumBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(destination);
        lock (_gate)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            _copying = true;
        }

        try
        {
            return _layered is null
                ? ContainedTreeReader.CopyFileNoLinks(_roots[0], relativePath, destination, maximumBytes, cancellationToken)
                : _layered.CopyFileNoLinks(relativePath, destination, maximumBytes, cancellationToken);
        }
        finally
        {
            lock (_gate)
            {
                _copying = false;
            }
        }
    }

    /// <summary>Consumes a bounded visible regular file without following source symbolic links.</summary>
    /// <remarks>
    /// The callback must synchronously consume the entire non-seekable stream and must not retain it.
    /// The caller must discard partial output on failure or cancellation. Cancellation is checked
    /// between synchronous reads; a blocked callback or filesystem read cannot be interrupted.
    /// </remarks>
    public void ConsumeFileMergedNoLinks(
        string relativePath, long maximumBytes, Action<Stream, long> consume, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(consume);
        lock (_gate)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            _copying = true;
        }

        try
        {
            if (_layered is null)
            {
                ContainedTreeReader.ConsumeFileNoLinks(_roots[0], relativePath, maximumBytes, consume, cancellationToken);
            }
            else
            {
                _layered.ConsumeFileNoLinks(relativePath, maximumBytes, consume, cancellationToken);
            }
        }
        finally
        {
            lock (_gate)
            {
                _copying = false;
            }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_copying)
            {
                throw new InvalidOperationException("The snapshot reader cannot be disposed during a copy.");
            }

            if (!_disposed)
            {
                _disposed = true;
                foreach (var root in _roots)
                {
                    root.Dispose();
                }

                return _lease.DisposeAsync();
            }
        }

        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_copying)
        {
            throw new InvalidOperationException("The snapshot reader cannot be reentered during a copy.");
        }

        _store.ThrowIfDisposed();
    }

    private static SnapshotReadEntry? ToEntry((FsStat Metadata, string? LinkTarget)? result)
    {
        if (result is not { } entry)
        {
            return null;
        }

        var stat = entry.Metadata;
        var type = stat.IsRegular ? SnapshotEntryType.RegularFile :
            stat.IsDirectory ? SnapshotEntryType.Directory :
            stat.IsSymlink ? SnapshotEntryType.Symlink :
            throw new StorageException(StorageErrorCodes.LayerRejected, "the requested entry type is unsupported");
        return new SnapshotReadEntry(type, stat.Size, stat.Permissions, stat.UserId, stat.GroupId, entry.LinkTarget)
        {
            ModifiedTime = DateTimeOffset.FromUnixTimeSeconds(stat.ModifySeconds)
                .AddTicks(stat.ModifyNanoseconds / 100),
        };
    }
}
