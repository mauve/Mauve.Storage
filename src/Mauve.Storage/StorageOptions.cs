namespace Mauve.Storage;

/// <summary>Storage backend selection.</summary>
public enum StorageBackendKind
{
    /// <summary>Choose btrfs, then reflink, then overlay from the probed store filesystem.</summary>
    Auto = 0,

    /// <summary>overlayfs layer directories (delta trees with whiteouts).</summary>
    Overlay = 1,

    /// <summary>btrfs subvolumes and snapshots.</summary>
    Btrfs = 2,

    /// <summary>Full trees cloned with <c>FICLONE</c> (XFS, btrfs, bcachefs).</summary>
    Reflink = 3,
}

/// <summary>How a backend materializes snapshot trees.</summary>
public enum TreeFormat
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>Every snapshot contains its complete tree; deletions are physical.</summary>
    Full = 1,

    /// <summary>Every snapshot contains only its changes; deletions are overlay whiteouts.</summary>
    Delta = 2,
}

/// <summary>Capabilities of the opened backend on the store filesystem.</summary>
[Flags]
public enum StorageCapabilities
{
    /// <summary>No optional capability.</summary>
    None = 0,

    /// <summary>Child snapshots are created in constant time by the filesystem.</summary>
    NativeSnapshots = 1,

    /// <summary>Child snapshots share file extents through reflinks.</summary>
    Reflink = 2,

    /// <summary>Per-snapshot byte quotas can be enforced.</summary>
    Quota = 4,

    /// <summary>Committed snapshots are immutable through a backend mechanism.</summary>
    EnforcedImmutability = 8,

    /// <summary>The store runs without host privileges.</summary>
    Rootless = 16,

    /// <summary>Clones fall back to data copies because the filesystem lacks reflinks.</summary>
    CopyFallback = 32,
}

/// <summary>Committed-layer immutability mode.</summary>
public enum LayerImmutability
{
    /// <summary>Committed snapshots are immutable through the backend mechanism (default).</summary>
    Enforced = 0,

    /// <summary>Immutability is a convention only; the store reports this through <see cref="StorageBackendInfo.Capabilities"/>.</summary>
    Advisory = 1,
}

/// <summary>The privilege model of the calling process.</summary>
public enum StorageIdentity
{
    /// <summary>The caller is root (UID 0 with the usual capabilities). Ownership, devices, quotas, and mounts are available.</summary>
    Root = 0,

    /// <summary>
    /// The caller is unprivileged. Image ownership must be squashed explicitly, device nodes other than
    /// overlay whiteouts, quotas, and convenience mounts fail closed, and overlay uses <c>user.overlay.*</c> xattrs.
    /// </summary>
    Rootless = 1,

    /// <summary>
    /// The caller is uid 0 inside a non-initial user namespace whose id map includes subordinate ranges
    /// (for example a prepared shell entered through newuidmap). Ownership is preserved and translated
    /// through that mapping, overlay uses <c>user.overlay.*</c> xattrs, and device nodes other than overlay
    /// whiteouts, quotas, and convenience mounts fail closed. The mapping is recorded in the store and a
    /// store can be reopened only under the same mapping.
    /// </summary>
    MappedRootless = 2,
}

/// <summary>Free-space and size targets for least-recently-used eviction.</summary>
/// <param name="MinimumFreeBytes">Evict until the store filesystem has at least this many available bytes; zero disables.</param>
/// <param name="MaximumStoreBytes">Evict until committed snapshots and blobs use at most this many bytes; zero disables.</param>
public readonly record struct EvictionPolicy(long MinimumFreeBytes, long MaximumStoreBytes)
{
    /// <summary>No eviction; collection removes only unreachable temporary and active content.</summary>
    public static EvictionPolicy None => default;

    /// <summary>True when any target is set.</summary>
    public bool IsEnabled => MinimumFreeBytes > 0 || MaximumStoreBytes > 0;
}

/// <summary>Options for <see cref="StorageStore.OpenAsync"/>.</summary>
/// <param name="Root">Absolute path of the store root directory. It is created if missing (parent must exist).</param>
public sealed record StorageStoreOptions(string Root)
{
    /// <summary>The backend to use; <see cref="StorageBackendKind.Auto"/> probes the filesystem.</summary>
    public StorageBackendKind Backend { get; init; } = StorageBackendKind.Auto;

    /// <summary>
    /// Backend implementations to consider, for example <c>OverlayBackend.Factory</c>,
    /// <c>BtrfsBackend.Factory</c>, and <c>ReflinkBackend.Factory</c>. Only listed backends can be selected.
    /// </summary>
    public IReadOnlyList<StorageBackendFactory> BackendFactories { get; init; } = [];

    /// <summary>Committed-layer immutability mode.</summary>
    public LayerImmutability Immutability { get; init; } = LayerImmutability.Enforced;

    /// <summary>Reflink backend only: copy data when the filesystem cannot clone extents.</summary>
    public bool AllowCopyFallback { get; init; }

    /// <summary>The privilege model of the calling process.</summary>
    public StorageIdentity Identity { get; init; } = StorageIdentity.Root;

    /// <summary>
    /// Requires an owner-only store root and exclusive process access for the
    /// lifetime of the opened store.
    /// </summary>
    public bool ExclusiveProcessAccess { get; init; }

    /// <summary>Default eviction targets for <see cref="StorageStore.CollectGarbageAsync"/>.</summary>
    public EvictionPolicy Eviction { get; init; }

    /// <summary>Upper bound on waiting for the store lock before failing.</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>The opened backend and its capabilities.</summary>
/// <param name="Kind">The selected backend.</param>
/// <param name="Format">How snapshots store their trees.</param>
/// <param name="Capabilities">Capabilities available on this store.</param>
/// <param name="MaximumChainDepth">The maximum number of committed ancestors a snapshot may have.</param>
public sealed record StorageBackendInfo(StorageBackendKind Kind, TreeFormat Format, StorageCapabilities Capabilities, int MaximumChainDepth)
{
    /// <summary>True when every flag in <paramref name="required"/> is present.</summary>
    public bool Supports(StorageCapabilities required) => (Capabilities & required) == required;
}

/// <summary>Options for <see cref="SnapshotStore.PrepareAsync"/>.</summary>
public sealed record PrepareOptions
{
    /// <summary>Default options: no quota.</summary>
    public static PrepareOptions Default { get; } = new();

    /// <summary>Maximum bytes the snapshot may write; <see langword="null"/> for none. Fails closed when unsupported.</summary>
    public long? QuotaBytes { get; init; }

    internal string? OciUnpackProvenance { get; init; }
}

/// <summary>Options for <see cref="StorageStore.CollectGarbageAsync"/>.</summary>
public sealed record GcOptions
{
    /// <summary>Collect unreachable content and use the store's configured eviction targets.</summary>
    public static GcOptions Default { get; } = new();

    /// <summary>Eviction targets overriding the store default; <see langword="null"/> uses the store default.</summary>
    public EvictionPolicy? Eviction { get; init; }

    /// <summary>Active snapshots and temporary entries younger than this are never collected.</summary>
    public TimeSpan MinimumAge { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>The outcome of a garbage collection.</summary>
/// <param name="RemovedBlobs">Blobs removed.</param>
/// <param name="RemovedSnapshots">Snapshots removed.</param>
/// <param name="ReclaimedBytes">Approximate bytes reclaimed.</param>
/// <param name="TargetsMet">False when eviction targets could not be met because remaining content is in use.</param>
public sealed record GcResult(int RemovedBlobs, int RemovedSnapshots, long ReclaimedBytes, bool TargetsMet);

/// <summary>Store space usage.</summary>
/// <param name="BlobBytes">Bytes used by blobs.</param>
/// <param name="SnapshotBytes">Approximate bytes used by snapshots (shared extents may be counted more than once).</param>
/// <param name="AvailableBytes">Bytes available to the caller on the store filesystem.</param>
/// <param name="TotalBytes">Total size of the store filesystem.</param>
public sealed record StoreUsage(long BlobBytes, long SnapshotBytes, long AvailableBytes, long TotalBytes);
