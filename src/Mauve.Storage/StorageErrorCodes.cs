namespace Mauve.Storage;

/// <summary>A catalogued Mauve.Storage diagnostic.</summary>
/// <param name="Code">The stable <c>MS-STORAGE-NNNN</c> code.</param>
/// <param name="Severity">The documented operator severity.</param>
/// <param name="RequirementId">The owning FEAT-21 requirement.</param>
/// <param name="Description">The diagnostic catalogue description.</param>
/// <param name="OperatorAction">The documented operator remediation action.</param>
public readonly record struct StorageErrorCodeDefinition(
    string Code,
    string Severity,
    string RequirementId,
    string Description,
    string OperatorAction);

/// <summary>Stable <c>MS-STORAGE-NNNN</c> diagnostic codes (FEAT-21).</summary>
public static class StorageErrorCodes
{
    /// <summary>The store root, layout, backend record, or store lock could not be opened.</summary>
    public const string StoreOpenFailed = "MS-STORAGE-0001";

    /// <summary>The selected backend or a requested capability is not supported by the host or store filesystem.</summary>
    public const string Unsupported = "MS-STORAGE-0002";

    /// <summary>Content did not match its expected digest or size.</summary>
    public const string DigestMismatch = "MS-STORAGE-0003";

    /// <summary>A blob, snapshot, or reference does not exist.</summary>
    public const string NotFound = "MS-STORAGE-0004";

    /// <summary>A snapshot key or reference name already exists.</summary>
    public const string AlreadyExists = "MS-STORAGE-0005";

    /// <summary>A snapshot is still a parent, referenced, leased, or mounted.</summary>
    public const string InUse = "MS-STORAGE-0006";

    /// <summary>Layer content or a snapshot pin was rejected by validation or path containment rules.</summary>
    public const string LayerRejected = "MS-STORAGE-0007";

    /// <summary>Layer content or storage inventory exceeded a configured size, entry, or path limit.</summary>
    public const string LimitExceeded = "MS-STORAGE-0008";

    /// <summary>A quota was requested but the store filesystem cannot enforce it.</summary>
    public const string QuotaUnavailable = "MS-STORAGE-0009";

    /// <summary>A filesystem operation failed.</summary>
    public const string IoFailed = "MS-STORAGE-0010";

    /// <summary>Garbage collection completed.</summary>
    public const string GarbageCollected = "MS-STORAGE-0011";

    /// <summary>An incomplete or corrupt store entry was discarded.</summary>
    public const string EntryDiscarded = "MS-STORAGE-0012";

    /// <summary>Lazy materialization was requested but is not implemented.</summary>
    public const string LazyMaterializationUnsupported = "MS-STORAGE-0013";

    /// <summary>A snapshot mount could not be created or removed.</summary>
    public const string MountFailed = "MS-STORAGE-0014";

    /// <summary>A snapshot chain exceeded the backend depth limit.</summary>
    public const string ChainTooDeep = "MS-STORAGE-0015";

    /// <summary>A layer was unpacked into a committed snapshot.</summary>
    public const string LayerUnpacked = "MS-STORAGE-0016";

    /// <summary>Compressed content could not be decompressed or used an unsupported media type.</summary>
    public const string DecompressionFailed = "MS-STORAGE-0017";

    /// <summary>A store quota or eviction target could not be met.</summary>
    public const string CapacityExhausted = "MS-STORAGE-0018";

    private static readonly StorageErrorCodeDefinition[] DefinitionArray =
    [
        new("MS-STORAGE-0001", "Error", "FEAT-21-003", "The storage root, layout, backend record, or store lock could not be opened.", "Check that the root exists on a supported local filesystem, is writable by the caller, and was created by the same backend and format version."),
        new("MS-STORAGE-0002", "Error", "FEAT-21-004", "The selected storage backend or a requested capability is not supported by the host or the store filesystem.", "Select a backend whose probe succeeds, move the store to a supporting filesystem, or remove the unsupported request."),
        new("MS-STORAGE-0003", "Error", "FEAT-21-002", "Content did not match its expected digest, diff ID, or size, so it was not published.", "Re-fetch the content from a trusted source; the store was left unchanged."),
        new("MS-STORAGE-0004", "Error", "FEAT-21-005", "A requested blob, snapshot, or reference does not exist in the store.", "Ingest or unpack the content first, or correct the requested key."),
        new("MS-STORAGE-0005", "Error", "FEAT-21-005", "A snapshot key or reference name already exists.", "Choose a unique key, or remove the existing entry when it is no longer used."),
        new("MS-STORAGE-0006", "Error", "FEAT-21-014", "A snapshot or blob is still a parent, referenced, leased, or mounted, so it was not removed.", "Remove dependent snapshots, references, leases, and mounts first."),
        new("MS-STORAGE-0007", "Error", "FEAT-21-011", "Layer content or a snapshot pin was rejected by validation or path containment rules.", "Inspect the reported entry or snapshot; use trusted storage and a compliant image or an explicitly reviewed unpack policy."),
        new("MS-STORAGE-0008", "Error", "FEAT-21-011", "Layer content or storage inventory exceeded a configured size, entry count, or path length limit.", "Use a smaller image or reduce the store inventory; raise configurable limits only after review."),
        new("MS-STORAGE-0009", "Error", "FEAT-21-015", "A quota was requested but the store filesystem cannot enforce it (missing project quota or qgroup support, or rootless mode).", "Format the filesystem with project quota support, enable btrfs quotas, run as root, or remove the quota request."),
        new("MS-STORAGE-0010", "Error", "FEAT-21-003", "A storage filesystem operation failed; the detail includes the operation and errno.", "Inspect the errno and free space, fix the host condition, and retry."),
        new("MS-STORAGE-0011", "Information", "FEAT-21-014", "Garbage collection completed and reports reclaimed blobs, snapshots, and bytes.", "No action required."),
        new("MS-STORAGE-0012", "Warning", "FEAT-21-003", "An incomplete or corrupt store entry was discarded during open or garbage collection.", "No action required unless repeated; repeated discards indicate crashes or disk faults."),
        new("MS-STORAGE-0013", "Error", "FEAT-21-019", "Lazy materialization was requested but is not implemented.", "Pull and unpack the full layer instead."),
        new("MS-STORAGE-0014", "Error", "FEAT-21-017", "A snapshot mount could not be created or removed.", "Inspect the errno; ensure the caller has mount privileges in its mount namespace and that the backend filesystem supports the mount."),
        new("MS-STORAGE-0015", "Error", "FEAT-21-007", "A snapshot chain exceeded the backend's maximum layer depth.", "Flatten the image or reduce its layer count."),
        new("MS-STORAGE-0016", "Information", "FEAT-21-010", "A layer was unpacked into a committed snapshot.", "No action required."),
        new("MS-STORAGE-0017", "Error", "FEAT-21-012", "Compressed content could not be decompressed or used an unsupported media type.", "Use a gzip, zstd, or uncompressed tar layer and verify the blob."),
        new("MS-STORAGE-0018", "Warning", "FEAT-21-014", "Garbage collection could not reach the configured free-space or size target because all remaining content is in use.", "Release references or leases, or increase store capacity."),
    ];

    /// <summary>The FEAT-21 diagnostic catalogue definitions.</summary>
    public static IReadOnlyList<StorageErrorCodeDefinition> Definitions => DefinitionArray;
}

/// <summary>A storage failure with its stable <c>MS-STORAGE-NNNN</c> diagnostic code.</summary>
/// <remarks>Creates a failure with an explicit code, detail, and optional errno.</remarks>
/// <param name="code">The stable <c>MS-STORAGE-NNNN</c> code.</param>
/// <param name="detail">Bounded detail text without secrets.</param>
/// <param name="errorNumber">The Linux errno, or zero.</param>
/// <param name="innerException">The underlying exception, if any.</param>
public sealed class StorageException(string code, string detail, int errorNumber = 0, Exception? innerException = null) : Exception(Format(code, detail, errorNumber), innerException)
{
    /// <summary>Creates a generic I/O failure.</summary>
    public StorageException()
        : this(StorageErrorCodes.IoFailed, "storage failure")
    {
    }

    /// <summary>Creates a generic I/O failure with <paramref name="message"/> as detail.</summary>
    public StorageException(string message)
        : this(StorageErrorCodes.IoFailed, message)
    {
    }

    /// <summary>Creates a generic I/O failure with detail and an inner exception.</summary>
    public StorageException(string message, Exception innerException)
        : this(StorageErrorCodes.IoFailed, message, 0, innerException)
    {
    }

    /// <summary>The stable <c>MS-STORAGE-NNNN</c> code.</summary>
    public string Code { get; } = code;

    /// <summary>Bounded detail text without secrets.</summary>
    public string Detail { get; } = detail;

    /// <summary>The Linux errno, or zero.</summary>
    public int ErrorNumber { get; } = errorNumber;

    private static string Format(string code, string detail, int errorNumber) =>
        errorNumber == 0 ? $"[{code}] {detail}" : $"[{code}] {detail} (errno {errorNumber})";
}
