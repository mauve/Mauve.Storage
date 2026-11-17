using Mauve.Storage.Trees;

namespace Mauve.Storage;

/// <summary>Metadata of an entry in a committed snapshot.</summary>
public sealed record SnapshotReadEntry(
    SnapshotEntryType Type, long Size, uint Mode, uint UserId, uint GroupId, string? LinkTarget);

/// <summary>
/// Bounded, contained reads from a committed snapshot. The store must
/// remain open until this reader is disposed. The reader owns a separate lease.
/// </summary>
public sealed class SnapshotReader : IAsyncDisposable
{
    private readonly StorageStore _store;
    private readonly Lease _lease;
    private readonly IReadOnlyList<Fd> _roots;
    private readonly ContainedLayeredTreeReader? _layered;
    private readonly Lock _gate = new();
    private bool _disposed;
    private bool _copying;

    internal SnapshotReader(StorageStore store, Lease lease, IReadOnlyList<Fd> roots, bool delta)
    {
        _store = store;
        _lease = lease;
        _roots = roots;
        _layered = delta ? new ContainedLayeredTreeReader(roots,
            store.IsRootless ? "user.overlay.opaque" : "trusted.overlay.opaque") : null;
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
        return new SnapshotReadEntry(type, stat.Size, stat.Permissions, stat.UserId, stat.GroupId, entry.LinkTarget);
    }
}
