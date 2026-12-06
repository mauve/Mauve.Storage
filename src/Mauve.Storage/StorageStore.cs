using System.Text;
using Mauve.Storage.Interop;
using Mauve.Storage.Trees;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;

namespace Mauve.Storage;

/// <summary>
/// A shared, crash-consistent store of blobs and snapshots rooted at one directory.
/// Several processes may open the same root; they coordinate with <c>flock</c> on <c>&lt;root&gt;/.lock</c>.
/// </summary>
/// <example>
/// <code>
/// await using var store = await StorageStore.OpenAsync(new StorageStoreOptions("/var/lib/example/storage")
/// {
///     BackendFactories = [BtrfsBackend.Factory, ReflinkBackend.Factory, OverlayBackend.Factory],
/// });
/// await using var lease = await store.AcquireLeaseAsync();
/// await using var container = await store.Snapshots.PrepareAsync(SnapshotKey.Create("example/container"), parent: null, PrepareOptions.Default, lease);
/// container.GetMountPlan(MountPlanOptions.Default).ApplyTo(sandboxBuilder);
/// </code>
/// </example>
public sealed class StorageStore : IAsyncDisposable
{
    internal const string FormatVersion = "1";
    private const string LockName = ".lock";
    internal const string ExclusiveProcessLockName = ".exclusive.lock";
    private const string BackendRecordName = "backend";

    private readonly Fd _root;
    private readonly StoreLock? _exclusiveProcessLock;
    private int _disposed;

    private StorageStore(
        Fd root, string rootPath, StorageStoreOptions options, StorageBackend backend, ILogger logger,
        bool pinnedRoot, StoreLock? exclusiveProcessLock)
    {
        _root = root;
        _exclusiveProcessLock = exclusiveProcessLock;
        BackendImplementation = backend;
        RootPath = rootPath;
        Options = options;
        Logger = logger;
        IsPinnedRoot = pinnedRoot;
        Layout = new StoreLayout(root);
        Backend = new StorageBackendInfo(backend.Kind, backend.Format, backend.Capabilities, backend.MaximumChainDepth);
        Blobs = new BlobStore(this);
        Snapshots = new SnapshotStore(this);
        References = new ReferenceStore(this);
    }

    /// <summary>The canonical root path; for a descriptor-rooted store this is a label, not a filesystem capability.</summary>
    public string RootPath { get; }

    /// <summary>The options the store was opened with.</summary>
    public StorageStoreOptions Options { get; }

    /// <summary>The selected backend and its capabilities.</summary>
    public StorageBackendInfo Backend { get; }

    /// <summary>The content-addressed blob store.</summary>
    public BlobStore Blobs { get; }

    /// <summary>The snapshot store.</summary>
    public SnapshotStore Snapshots { get; }

    /// <summary>Named garbage-collection roots.</summary>
    public ReferenceStore References { get; }

    internal ILogger Logger { get; }

    internal StoreLayout Layout { get; }

    internal StorageBackend BackendImplementation { get; }

    internal bool IsRootless => Options.Identity is StorageIdentity.Rootless or StorageIdentity.MappedRootless;

    internal bool MapsOwnership => Options.Identity == StorageIdentity.MappedRootless;

    internal bool IsPinnedRoot { get; }

    /// <summary>
    /// Opens (creating if needed) the store at <see cref="StorageStoreOptions.Root"/>, selects and probes the
    /// backend, and removes abandoned temporary entries when no other process is using the store.
    /// </summary>
    /// <exception cref="StorageException">The root, lock, or backend record is unusable (<c>MS-STORAGE-0001</c>), or the backend is unsupported (<c>MS-STORAGE-0002</c>).</exception>
    public static ValueTask<StorageStore> OpenAsync(StorageStoreOptions options, ILoggerFactory? loggerFactory = null, CancellationToken cancellationToken = default)
    {
        ValidateOptions(options);
        cancellationToken.ThrowIfCancellationRequested();
        var logger = (loggerFactory?.CreateLogger("Mauve.Storage")) ?? NullLogger.Instance;
        try
        {
            return new ValueTask<StorageStore>(Open(options, logger, cancellationToken));
        }
        catch (StorageException exception)
        {
            StorageLog.StoreOpenFailed(logger, options.Root, exception.Message);
            throw;
        }
    }

    /// <summary>Opens a store from a caller-owned directory handle without resolving <see cref="StorageStoreOptions.Root"/>.</summary>
    /// <remarks>
    /// The store retains an independent handle. The options root is a label only;
    /// pathname mount plans are unavailable. The caller must trust and protect the
    /// store contents and procfs for the lifetime of the store.
    /// </remarks>
    public static ValueTask<StorageStore> OpenPinnedAsync(
        SafeFileHandle directory, StorageStoreOptions options, ILoggerFactory? loggerFactory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ValidateOptions(options);
        cancellationToken.ThrowIfCancellationRequested();
        var logger = (loggerFactory?.CreateLogger("Mauve.Storage")) ?? NullLogger.Instance;
        try
        {
            ValidateIdentity(options);
            var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root));
            return new ValueTask<StorageStore>(OpenRoot(Fs.OpenRootDirectory(directory), rootPath, options, logger, true, cancellationToken));
        }
        catch (StorageException exception)
        {
            StorageLog.StoreOpenFailed(logger, options.Root, exception.Message);
            throw;
        }
    }

    /// <summary>Acquires a lease that protects snapshots and blobs added to it while it is held.</summary>
    /// <remarks>A lease lives until disposed or until the owning process exits.</remarks>
    public ValueTask<Lease> AcquireLeaseAsync(CancellationToken cancellationToken = default)
    {
        using var guard = EnterShared(cancellationToken);
        return new ValueTask<Lease>(Lease.Create(this));
    }

    /// <summary>
    /// Collects garbage under the exclusive store lock: removes dead leases, temporary entries, and unrooted
    /// active snapshots and views, then evicts unreferenced committed snapshots and blobs in least-recently-used
    /// order until the eviction targets are met.
    /// </summary>
    public ValueTask<GcResult> CollectGarbageAsync(GcOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= GcOptions.Default;
        using var guard = EnterExclusive(cancellationToken);
        return ValueTask.FromResult(new GarbageCollector(this, options).Run(cancellationToken));
    }

    /// <summary>
    /// Removes at most one least-recently-used eligible committed snapshot without evicting blobs.
    /// The caller can query actual free space before deciding whether to call again.
    /// </summary>
    /// <remarks>
    /// The store contents must be trusted and protected from uncoordinated modification.
    /// An error after the committed name is unlinked can leave an orphan for later recovery.
    /// </remarks>
    public ValueTask<SnapshotKey?> EvictOldestSnapshotAsync(CancellationToken cancellationToken = default)
    {
        using var guard = EnterExclusive(cancellationToken);
        return ValueTask.FromResult(new SnapshotEviction(this).Evict(cancellationToken));
    }

    /// <summary>Returns store space usage.</summary>
    public ValueTask<StoreUsage> GetUsageAsync(CancellationToken cancellationToken = default)
    {
        using var guard = EnterShared(cancellationToken);
        var blobs = Blobs.MeasureAll();
        var snapshots = Snapshots.MeasureAll(cancellationToken);
        var statfs = Fs.StatFs(_root);
        return ValueTask.FromResult(new StoreUsage(
            blobs,
            snapshots,
            (long)statfs.AvailableBlocks * statfs.BlockSize,
            (long)statfs.Blocks * statfs.BlockSize));
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        DisposeCore();
        return ValueTask.CompletedTask;
    }

    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                BackendImplementation.Dispose();
            }
            finally
            {
                try
                {
                    Layout.Dispose();
                }
                finally
                {
                    try
                    {
                        _root.Dispose();
                    }
                    finally
                    {
                        _exclusiveProcessLock?.Dispose();
                    }
                }
            }
        }
    }

    internal StoreLock EnterShared(CancellationToken cancellationToken) => StoreLock.Acquire(this, _root, LibC.LockShared, cancellationToken);

    internal StoreLock EnterExclusive(CancellationToken cancellationToken) => StoreLock.Acquire(this, _root, LibC.LockExclusive, cancellationToken);

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    internal void ThrowIfPathPlanUnavailable()
    {
        if (IsPinnedRoot)
        {
            throw new StorageException(StorageErrorCodes.Unsupported, "pathname mount plans are unavailable for descriptor-rooted stores");
        }
    }

    internal void VerifyRootPath(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (IsPinnedRoot)
        {
            return;
        }

        using var reopened = Fs.OpenRootDirectoryNoLinks(RootPath);
        if (!BackendImplementation.SameDirectory(_root, reopened))
        {
            throw new StorageException(StorageErrorCodes.StoreOpenFailed,
                "the store root path no longer identifies the opened store");
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    internal string DataPath(string id) => string.Concat(RootPath, "/snapshots/", id, "/", StorageBackend.DataName);

    internal string WorkPath(string id) => string.Concat(RootPath, "/snapshots/", id, "/", StorageBackend.WorkName);

    private static StorageStore Open(StorageStoreOptions options, ILogger logger, CancellationToken cancellationToken)
    {
        ValidateIdentity(options);
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root));
        if (LibC.MkdirAt(LibC.AtFdCwd, rootPath, 0x1C0) != 0 && System.Runtime.InteropServices.Marshal.GetLastPInvokeError() != LibC.Eexist)
        {
            throw Fs.LastError("mkdir", rootPath, StorageErrorCodes.StoreOpenFailed);
        }

        return OpenRoot(Fs.OpenRootDirectory(rootPath), rootPath, options, logger, false, cancellationToken);
    }

    private static void ValidateOptions(StorageStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Root);
        ArgumentNullException.ThrowIfNull(options.BackendFactories);
        if (!Path.IsPathFullyQualified(options.Root))
        {
            throw new ArgumentException("The store root must be an absolute path.", nameof(options));
        }

        if (options.BackendFactories.Count == 0)
        {
            throw new ArgumentException("At least one backend factory is required.", nameof(options));
        }

        if (options.LockTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "LockTimeout must be positive.");
        }
    }

    private static void ValidateIdentity(StorageStoreOptions options)
    {
        if (options.Identity == StorageIdentity.Root && LibC.GetEffectiveUserId() != 0)
        {
            throw new StorageException(StorageErrorCodes.Unsupported, "StorageIdentity.Root requires an effective UID of 0; use StorageIdentity.Rootless");
        }

        if (options.Identity == StorageIdentity.MappedRootless)
        {
            _ = MappedIdentityProfile.RequireCurrent();
        }
    }

    private static StorageStore OpenRoot(
        Fd root, string rootPath, StorageStoreOptions options, ILogger logger, bool pinnedRoot, CancellationToken cancellationToken)
    {
        StoreLock? exclusiveProcessLock = null;
        try
        {
            var stat = Fs.Fstat(root);
            if (stat.UserId != LibC.GetEffectiveUserId())
            {
                throw new StorageException(StorageErrorCodes.StoreOpenFailed, "the store root must be owned by the calling user");
            }

            if ((stat.Permissions & 0x12) != 0)
            {
                throw new StorageException(StorageErrorCodes.StoreOpenFailed, "the store root must not be group- or world-writable");
            }

            if (options.ExclusiveProcessAccess && (stat.Permissions & 0x3F) != 0)
            {
                throw new StorageException(StorageErrorCodes.StoreOpenFailed,
                    "exclusive process access requires an owner-only store root");
            }

            var statfs = Fs.StatFs(root);
            if (statfs.Type == LibC.OverlaySuperMagic)
            {
                throw new StorageException(StorageErrorCodes.Unsupported, "the store root must not be on overlayfs");
            }

            if (options.ExclusiveProcessAccess)
            {
                exclusiveProcessLock = StoreLock.AcquireExclusiveProcess(root, cancellationToken);
            }

            using (var lockFile = Fs.Open(root, LockName, LibC.OReadWrite | LibC.OCreate, 0x180))
            {
                Fs.Lock(lockFile, LibC.LockShared, cancellationToken);
            }

            var context = new BackendContext(root, rootPath, options, logger);
            var recorded = ReadBackendRecord(root);
            MappedIdentityProfile.Enforce(root, options.Identity, recorded is null);
            var (factory, probe) = SelectBackend(context, recorded);
            var backend = factory.Open(context, probe);
            var store = new StorageStore(root, rootPath, options, backend, logger, pinnedRoot, exclusiveProcessLock);
            try
            {
                store.Initialize(recorded is null, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return store;
            }
            catch
            {
                store.DisposeCore();
                throw;
            }
        }
        catch
        {
            exclusiveProcessLock?.Dispose();
            root.Dispose();
            throw;
        }
    }

    private static string BackendName(StorageBackendKind kind) => kind switch
    {
        StorageBackendKind.Overlay => "overlay",
        StorageBackendKind.Btrfs => "btrfs",
        StorageBackendKind.Reflink => "reflink",
        StorageBackendKind.Auto => throw new ArgumentOutOfRangeException(nameof(kind)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static StorageBackendKind? ReadBackendRecord(Fd root)
    {
        if (!Fs.TryReadSmallFile(root, BackendRecordName, out var content))
        {
            return null;
        }

        var parts = content.Trim().Split(' ');
        var kind = parts.Length == 2 && parts[1] == FormatVersion ? parts[0] switch
        {
            "overlay" => StorageBackendKind.Overlay,
            "btrfs" => StorageBackendKind.Btrfs,
            "reflink" => StorageBackendKind.Reflink,
            _ => StorageBackendKind.Auto,
        } : StorageBackendKind.Auto;
        if (kind == StorageBackendKind.Auto)
        {
            throw new StorageException(StorageErrorCodes.StoreOpenFailed, $"unsupported backend record '{Fs.Bounded(content.Trim())}'; expected format version {FormatVersion}");
        }

        return kind;
    }

    private static (StorageBackendFactory Factory, BackendProbe Probe) SelectBackend(BackendContext context, StorageBackendKind? recorded)
    {
        var requested = context.Options.Backend;
        if (recorded is { } existing)
        {
            if (requested != StorageBackendKind.Auto && requested != existing)
            {
                throw new StorageException(StorageErrorCodes.StoreOpenFailed, $"the store was created with the {existing} backend, not {requested}");
            }

            requested = existing;
        }

        StorageBackendKind[] order = requested == StorageBackendKind.Auto
            ? [StorageBackendKind.Btrfs, StorageBackendKind.Reflink, StorageBackendKind.Overlay]
            : [requested];
        var reasons = new StringBuilder();
        foreach (var kind in order)
        {
            var factory = context.Options.BackendFactories.FirstOrDefault(candidate => candidate.Kind == kind);
            if (factory is null)
            {
                _ = reasons.Append(kind).Append(": not configured; ");
                continue;
            }

            var probe = factory.Probe(context);
            if (probe.Supported)
            {
                return (factory, probe);
            }

            _ = reasons.Append(kind).Append(": ").Append(probe.Reason).Append("; ");
        }

        throw new StorageException(StorageErrorCodes.Unsupported, $"no usable storage backend ({reasons.ToString().TrimEnd(' ', ';')})");
    }

    private void Initialize(bool create, CancellationToken cancellationToken)
    {
        using (EnterShared(cancellationToken))
        {
            Layout.Create();
            if (create)
            {
                var record = Encoding.UTF8.GetBytes($"{BackendName(BackendImplementation.Kind)} {FormatVersion}\n");
                try
                {
                    var temp = Fs.TempName();
                    using (var file = Fs.Open(_root, temp, LibC.OWriteOnly | LibC.OCreate | LibC.OExclusive, 0x1A4))
                    {
                        Fs.WriteAll(file, record);
                        Fs.Fsync(file);
                    }

                    try
                    {
                        Fs.Rename(_root, temp, _root, BackendRecordName, LibC.RenameNoReplace);
                    }
                    catch (StorageException exception) when (exception.Code == StorageErrorCodes.AlreadyExists)
                    {
                        _ = Fs.TryUnlink(_root, temp);
                        if (ReadBackendRecord(_root) != BackendImplementation.Kind)
                        {
                            throw new StorageException(StorageErrorCodes.StoreOpenFailed, "a concurrent open created the store with a different backend");
                        }
                    }

                    Fs.Fsync(_root);
                }
                catch (StorageException exception) when (exception.Code != StorageErrorCodes.StoreOpenFailed)
                {
                    throw new StorageException(StorageErrorCodes.StoreOpenFailed, "the backend record could not be written", exception.ErrorNumber, exception);
                }
            }
        }

        using var exclusive = StoreLock.TryAcquireExclusive(this, _root);
        if (exclusive is not null)
        {
            new GarbageCollector(this, GcOptions.Default with { MinimumAge = TimeSpan.Zero }).PurgeTemporary(cancellationToken);
        }
    }
}

/// <summary>A held store lock (separate open file description per holder).</summary>
internal sealed class StoreLock : IDisposable
{
    private readonly Fd _fd;

    private StoreLock(Fd fd)
    {
        _fd = fd;
    }

    public static StoreLock AcquireExclusiveProcess(Fd root, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fd = Fs.Open(root, StorageStore.ExclusiveProcessLockName,
            LibC.OReadWrite | LibC.OCreate, 0x180);
        try
        {
            if (!Fs.TryLock(fd, LibC.LockExclusive))
            {
                throw new StorageException(StorageErrorCodes.StoreOpenFailed,
                    "the store is already open for exclusive process access");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var held = new StoreLock(fd);
            fd = null;
            return held;
        }
        finally
        {
            fd?.Dispose();
        }
    }

    public static StoreLock Acquire(StorageStore store, Fd root, int operation, CancellationToken cancellationToken)
    {
        store.ThrowIfDisposed();
        var fd = Fs.Open(root, ".lock", LibC.OReadWrite);
        try
        {
            using var timeout = new CancellationTokenSource(store.Options.LockTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                Fs.Lock(fd, operation, linked.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new StorageException(StorageErrorCodes.StoreOpenFailed, "timed out waiting for the store lock");
            }

            var held = new StoreLock(fd);
            fd = null;
            return held;
        }
        finally
        {
            fd?.Dispose();
        }
    }

    public static StoreLock? TryAcquireExclusive(StorageStore store, Fd root)
    {
        store.ThrowIfDisposed();
        var fd = Fs.Open(root, ".lock", LibC.OReadWrite);
        try
        {
            if (!Fs.TryLock(fd, LibC.LockExclusive))
            {
                return null;
            }

            var held = new StoreLock(fd);
            fd = null;
            return held;
        }
        finally
        {
            fd?.Dispose();
        }
    }

    public void Dispose() => _fd.Dispose();
}

/// <summary>Open descriptors for the fixed store directories.</summary>
internal sealed class StoreLayout(Fd root) : IDisposable
{
    private Fd? _blobs256;
    private Fd? _blobs512;
    private Fd? _ingest;
    private Fd? _snapshots;
    private Fd? _namesRoot;
    private Fd? _active;
    private Fd? _committed;
    private Fd? _views;
    private Fd? _refs;
    private Fd? _leases;
    private Fd? _trash;
    private Fd? _mounts;

    public Fd Root => root;

    public Fd Blobs256 => _blobs256 ?? throw new InvalidOperationException();

    public Fd Blobs512 => _blobs512 ?? throw new InvalidOperationException();

    public Fd Ingest => _ingest ?? throw new InvalidOperationException();

    public Fd Snapshots => _snapshots ?? throw new InvalidOperationException();

    public Fd Names => _namesRoot ?? throw new InvalidOperationException();

    public Fd Active => _active ?? throw new InvalidOperationException();

    public Fd Committed => _committed ?? throw new InvalidOperationException();

    public Fd Views => _views ?? throw new InvalidOperationException();

    public Fd References => _refs ?? throw new InvalidOperationException();

    public Fd Leases => _leases ?? throw new InvalidOperationException();

    public Fd Trash => _trash ?? throw new InvalidOperationException();

    public Fd Mounts => _mounts ?? throw new InvalidOperationException();

    public Fd Blobs(DigestAlgorithm algorithm) => algorithm == DigestAlgorithm.Sha512 ? Blobs512 : Blobs256;

    public void Create()
    {
        using (var blobs = Fs.EnsureDirectory(root, "blobs", 0x1C0))
        {
            _blobs256 = Fs.EnsureDirectory(blobs, "sha256", 0x1C0);
            _blobs512 = Fs.EnsureDirectory(blobs, "sha512", 0x1C0);
        }

        _ingest = Fs.EnsureDirectory(root, "ingest", 0x1C0);
        _snapshots = Fs.EnsureDirectory(root, "snapshots", 0x1ED);
        _namesRoot = Fs.EnsureDirectory(root, "names", 0x1C0);
        _active = Fs.EnsureDirectory(_namesRoot, "active", 0x1C0);
        _committed = Fs.EnsureDirectory(_namesRoot, "committed", 0x1C0);
        _views = Fs.EnsureDirectory(_namesRoot, "view", 0x1C0);
        _refs = Fs.EnsureDirectory(root, "refs", 0x1C0);
        _leases = Fs.EnsureDirectory(root, "leases", 0x1C0);
        _trash = Fs.EnsureDirectory(root, "trash", 0x1C0);
        _mounts = Fs.EnsureDirectory(root, "mnt", 0x1C0);
        Fs.Fsync(root);
    }

    public void Dispose()
    {
        _blobs256?.Dispose();
        _blobs512?.Dispose();
        _ingest?.Dispose();
        _snapshots?.Dispose();
        _namesRoot?.Dispose();
        _active?.Dispose();
        _committed?.Dispose();
        _views?.Dispose();
        _refs?.Dispose();
        _leases?.Dispose();
        _trash?.Dispose();
        _mounts?.Dispose();
    }
}
