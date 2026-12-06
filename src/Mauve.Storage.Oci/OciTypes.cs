using System.Security.Cryptography;
using System.Text;

namespace Mauve.Storage.Oci;

/// <summary>The compression of an OCI layer blob.</summary>
public enum OciCompression
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>A plain tar stream.</summary>
    Uncompressed = 1,

    /// <summary>gzip (RFC 1952). Also accepts eStargz blobs as plain gzip.</summary>
    Gzip = 2,

    /// <summary>zstd (RFC 8878), decoded with the pinned libzstd. Also accepts zstd:chunked blobs as plain zstd.</summary>
    Zstd = 3,
}

/// <summary>OCI and Docker layer media types understood by <see cref="OciLayerStore"/>.</summary>
public static class OciMediaTypes
{
    /// <summary>An uncompressed OCI layer.</summary>
    public const string Layer = "application/vnd.oci.image.layer.v1.tar";

    /// <summary>A gzip-compressed OCI layer.</summary>
    public const string LayerGzip = "application/vnd.oci.image.layer.v1.tar+gzip";

    /// <summary>A zstd-compressed OCI layer.</summary>
    public const string LayerZstd = "application/vnd.oci.image.layer.v1.tar+zstd";

    /// <summary>A deprecated uncompressed non-distributable OCI layer.</summary>
    public const string NondistributableLayer = "application/vnd.oci.image.layer.nondistributable.v1.tar";

    /// <summary>A deprecated gzip-compressed non-distributable OCI layer.</summary>
    public const string NondistributableLayerGzip = "application/vnd.oci.image.layer.nondistributable.v1.tar+gzip";

    /// <summary>A deprecated zstd-compressed non-distributable OCI layer.</summary>
    public const string NondistributableLayerZstd = "application/vnd.oci.image.layer.nondistributable.v1.tar+zstd";

    /// <summary>A Docker image manifest v2 schema 2 layer (gzip).</summary>
    public const string DockerLayerGzip = "application/vnd.docker.image.rootfs.diff.tar.gzip";

    /// <summary>A Docker foreign layer (gzip).</summary>
    public const string DockerForeignLayerGzip = "application/vnd.docker.image.rootfs.foreign.diff.tar.gzip";

    /// <summary>Returns the compression of a supported layer media type.</summary>
    /// <returns><see langword="false"/> for unsupported media types.</returns>
    public static bool TryGetCompression(string? mediaType, out OciCompression compression)
    {
        compression = mediaType switch
        {
            Layer or NondistributableLayer => OciCompression.Uncompressed,
            LayerGzip or NondistributableLayerGzip or DockerLayerGzip or DockerForeignLayerGzip => OciCompression.Gzip,
            LayerZstd or NondistributableLayerZstd => OciCompression.Zstd,
            _ => OciCompression.None,
        };
        return compression != OciCompression.None;
    }

    /// <summary>Returns the OCI layer media type for <paramref name="compression"/>.</summary>
    public static string ForCompression(OciCompression compression) => compression switch
    {
        OciCompression.Uncompressed => Layer,
        OciCompression.Gzip => LayerGzip,
        OciCompression.Zstd => LayerZstd,
        OciCompression.None => throw new ArgumentOutOfRangeException(nameof(compression)),
        _ => throw new ArgumentOutOfRangeException(nameof(compression)),
    };
}

/// <summary>The digest of an uncompressed layer tar stream (OCI <c>rootfs.diff_ids</c>).</summary>
/// <param name="Digest">The uncompressed tar digest.</param>
public readonly record struct DiffId(Digest Digest)
{
    /// <summary>Parses <c>algorithm:hex</c>.</summary>
    public static DiffId Parse(string value) => new(Digest.Parse(value));

    /// <inheritdoc />
    public override string ToString() => Digest.ToString();
}

/// <summary>
/// The OCI chain ID of a layer stack: <c>ChainID(L0) = DiffID(L0)</c> and
/// <c>ChainID(L0..Ln) = sha256(ChainID(L0..Ln-1) + " " + DiffID(Ln))</c>. Identical stacks share one
/// committed snapshot in an <see cref="OciLayerStore"/>.
/// </summary>
/// <param name="Digest">The chain digest.</param>
public readonly record struct ChainId(Digest Digest)
{
    private const string KeyPrefix = "oci/chain/";

    /// <summary>The snapshot key under which <see cref="OciLayerStore"/> commits this chain.</summary>
    public SnapshotKey SnapshotKey => SnapshotKey.Create(KeyPrefix + Digest);

    /// <summary>Parses <c>algorithm:hex</c>.</summary>
    public static ChainId Parse(string value) => new(Digest.Parse(value));

    /// <summary>Returns the chain ID of <paramref name="parent"/> extended by <paramref name="diffId"/>.</summary>
    public static ChainId Next(ChainId? parent, DiffId diffId)
    {
        diffId.Digest.ThrowIfInvalid(nameof(diffId));
        if (parent is not { } previous)
        {
            return new ChainId(diffId.Digest);
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        _ = SHA256.HashData(Encoding.ASCII.GetBytes(previous.Digest + " " + diffId.Digest), hash);
        return new ChainId(Digest.FromHash(DigestAlgorithm.Sha256, hash));
    }

    /// <summary>Returns the chain IDs of every prefix of <paramref name="diffIds"/>.</summary>
    public static IReadOnlyList<ChainId> Compute(IReadOnlyList<DiffId> diffIds)
    {
        ArgumentNullException.ThrowIfNull(diffIds);
        var result = new ChainId[diffIds.Count];
        ChainId? parent = null;
        for (var i = 0; i < diffIds.Count; i++)
        {
            parent = result[i] = Next(parent, diffIds[i]);
        }

        return result;
    }

    /// <summary>Returns the chain ID encoded in an <see cref="OciLayerStore"/> snapshot key.</summary>
    public static bool TryFromSnapshotKey(SnapshotKey key, out ChainId chainId)
    {
        chainId = default;
        var value = key.Value;
        if (!value.StartsWith(KeyPrefix, StringComparison.Ordinal) || !Digest.TryParse(value[KeyPrefix.Length..], out var digest))
        {
            return false;
        }

        chainId = new ChainId(digest);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Digest.ToString();
}

/// <summary>An OCI layer descriptor. The blob must already be in the store's <see cref="BlobStore"/>.</summary>
/// <param name="MediaType">The layer media type (see <see cref="OciMediaTypes"/>).</param>
/// <param name="Digest">The compressed blob digest.</param>
/// <param name="Size">The compressed blob size in bytes.</param>
public sealed record OciLayerDescriptor(string MediaType, Digest Digest, long Size)
{
    /// <summary>
    /// The uncompressed digest from the image configuration, when known. Supplying it lets
    /// <see cref="OciLayerStore.UnpackAsync"/> reuse an existing chain without reading the blob, and it is verified on unpack.
    /// </summary>
    public DiffId? DiffId { get; init; }
}

/// <summary>Resource limits applied while unpacking one layer.</summary>
/// <param name="MaximumCompressedBytes">Maximum blob size.</param>
/// <param name="MaximumExpandedBytes">Maximum decompressed tar stream size.</param>
/// <param name="MaximumFileBytes">Maximum size of one regular file.</param>
/// <param name="MaximumEntries">Maximum tar entries.</param>
/// <param name="MaximumPathCharacters">Maximum entry path and link target length.</param>
public sealed record OciLayerLimits(
    long MaximumCompressedBytes,
    long MaximumExpandedBytes,
    long MaximumFileBytes,
    int MaximumEntries,
    int MaximumPathCharacters)
{
    /// <summary>2 GiB compressed, 8 GiB expanded, 2 GiB per file, one million entries, 4096-character paths.</summary>
    public static OciLayerLimits Default { get; } = new(
        2L * 1024 * 1024 * 1024,
        8L * 1024 * 1024 * 1024,
        2L * 1024 * 1024 * 1024,
        1_000_000,
        4096);

    /// <summary>Throws when a limit is not positive or the file limit exceeds the expanded limit.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumCompressedBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumExpandedBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumFileBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumPathCharacters);
        if (MaximumFileBytes > MaximumExpandedBytes)
        {
            throw new ArgumentException("The maximum file size cannot exceed the maximum expanded layer size.", nameof(MaximumFileBytes));
        }
    }
}

/// <summary>Maps layer user and group IDs into a host range: ID <c>n</c> becomes <c>HostBase + n</c>.</summary>
/// <param name="HostBase">The first host ID.</param>
/// <param name="Count">The number of mapped IDs; layer IDs at or above it are rejected (<c>MS-STORAGE-0007</c>).</param>
public sealed record OciIdShift(uint HostBase, uint Count)
{
    internal uint Map(uint id, string path) =>
        id < Count && (ulong)HostBase + id <= uint.MaxValue
            ? HostBase + id
            : throw new StorageException(StorageErrorCodes.LayerRejected, $"'{path}': ID {id} is outside the ID shift range");
}

/// <summary>How symbolic link targets are stored.</summary>
public enum OciSymlinkPolicy
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>Store targets verbatim (OCI fidelity). Containment is the job of the consumer's path resolution.</summary>
    Verbatim = 1,

    /// <summary>
    /// Rewrite absolute targets as relative ones anchored at the layer root and reject targets whose
    /// <c>..</c> components leave the root (<c>MS-STORAGE-0007</c>). Requires <see cref="ParentSymlinkPolicy.Reject"/>
    /// so that every link's lexical parent is its physical parent.
    /// </summary>
    Contain = 2,
}

/// <summary>How an OCI layer tar stream is applied to a snapshot.</summary>
public sealed record OciUnpackPolicy
{
    /// <summary>
    /// Full OCI fidelity (the default): ownership, set-ID bits, devices, FIFOs, <c>security.capability</c>
    /// and <c>user.*</c> attributes, verbatim symbolic links, and in-root parent link resolution.
    /// </summary>
    public static OciUnpackPolicy FullOci { get; } = new();

    /// <summary><see cref="FullOci"/> for rootless stores: ownership is squashed and device nodes are rejected.</summary>
    public static OciUnpackPolicy FullOciRootless { get; } = new()
    {
        Ownership = OwnershipMode.Squash,
        AllowDeviceNodes = false,
        AllowedExtendedAttributes = ["user."],
    };

    /// <summary>
    /// A conservative profile for untrusted images: squashed ownership, no group/other write or set-ID
    /// bits, forced owner access, no devices or FIFOs, extended attributes dropped, <c>:</c> and <c>\</c>
    /// rejected in names, contained symbolic links, rejected parent links, and hard links only to regular files.
    /// </summary>
    public static OciUnpackPolicy Strict { get; } = new()
    {
        Ownership = OwnershipMode.Squash,
        ModeMask = 0x3ED,
        ForceOwnerAccess = true,
        AllowDeviceNodes = false,
        AllowFifos = false,
        AllowedExtendedAttributes = [],
        DropDisallowedExtendedAttributes = true,
        RejectUnsafeNames = true,
        Symlinks = OciSymlinkPolicy.Contain,
        ParentSymlinks = ParentSymlinkPolicy.Reject,
        HardLinksToRegularFilesOnly = true,
    };

    /// <summary>Resource limits. Defaults to <see cref="OciLayerLimits.Default"/>.</summary>
    public OciLayerLimits Limits { get; init; } = OciLayerLimits.Default;

    /// <summary>Ownership handling. Single-ID rootless stores require <see cref="OwnershipMode.Squash"/>.</summary>
    public OwnershipMode Ownership { get; init; } = OwnershipMode.Preserve;

    /// <summary>An optional ID shift applied with <see cref="OwnershipMode.Preserve"/>.</summary>
    public OciIdShift? IdShift { get; init; }

    /// <summary>Permission bits kept from the tar header (<c>07777</c> keeps everything including set-ID and sticky).</summary>
    public uint ModeMask { get; init; } = 0xFFF;

    /// <summary>Force owner read/write on files and read/write/search on directories.</summary>
    public bool ForceOwnerAccess { get; init; }

    /// <summary>Allow character and block devices; otherwise they are rejected (<c>MS-STORAGE-0007</c>).</summary>
    public bool AllowDeviceNodes { get; init; } = true;

    /// <summary>Allow named pipes; otherwise they are rejected (<c>MS-STORAGE-0007</c>).</summary>
    public bool AllowFifos { get; init; } = true;

    /// <summary>Allowed extended attribute names; an entry ending in <c>.</c> is a prefix. <c>*.overlay.*</c> is never allowed.</summary>
    public IReadOnlyList<string> AllowedExtendedAttributes { get; init; } = ["security.capability", "user."];

    /// <summary>Drop (and log <c>MS-STORAGE-0012</c>) rather than reject disallowed extended attributes.</summary>
    public bool DropDisallowedExtendedAttributes { get; init; }

    /// <summary>Reject names that are absolute or contain <c>:</c> or <c>\</c>; otherwise a leading <c>/</c> is stripped.</summary>
    public bool RejectUnsafeNames { get; init; }

    /// <summary>Symbolic link target handling. Defaults to <see cref="OciSymlinkPolicy.Verbatim"/>.</summary>
    public OciSymlinkPolicy Symlinks { get; init; } = OciSymlinkPolicy.Verbatim;

    /// <summary>Parent symbolic link handling. Defaults to <see cref="ParentSymlinkPolicy.ResolveInRoot"/>.</summary>
    public ParentSymlinkPolicy ParentSymlinks { get; init; } = ParentSymlinkPolicy.ResolveInRoot;

    /// <summary>Reject hard links whose target is not an existing regular file.</summary>
    public bool HardLinksToRegularFilesOnly { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Limits);
        Limits.Validate();
        ArgumentNullException.ThrowIfNull(AllowedExtendedAttributes);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        foreach (var attribute in AllowedExtendedAttributes)
        {
            ArgumentNullException.ThrowIfNull(attribute);
            try
            {
                _ = utf8.GetByteCount(attribute);
            }
            catch (EncoderFallbackException exception)
            {
                throw new ArgumentException("The unpack policy contains an invalid extended attribute name.", nameof(AllowedExtendedAttributes), exception);
            }
        }

        if (Ownership is not (OwnershipMode.Preserve or OwnershipMode.Squash) ||
            ParentSymlinks is not (ParentSymlinkPolicy.ResolveInRoot or ParentSymlinkPolicy.Reject) ||
            Symlinks is not (OciSymlinkPolicy.Verbatim or OciSymlinkPolicy.Contain) ||
            (ModeMask & ~0xFFFu) != 0)
        {
            throw new ArgumentException("The unpack policy has an unspecified or invalid value.", nameof(OciUnpackOptions.Policy));
        }

        if (Symlinks == OciSymlinkPolicy.Contain && ParentSymlinks != ParentSymlinkPolicy.Reject)
        {
            throw new ArgumentException("Contained symbolic links require ParentSymlinkPolicy.Reject.", nameof(OciUnpackOptions.Policy));
        }

        if (IdShift is not null && Ownership != OwnershipMode.Preserve)
        {
            throw new ArgumentException("An ID shift requires OwnershipMode.Preserve.", nameof(OciUnpackOptions.Policy));
        }
    }

    internal bool IsAllowedAttribute(string name)
    {
        if (name.Contains(".overlay.", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var allowed in AllowedExtendedAttributes)
        {
            if (allowed.EndsWith('.') ? name.StartsWith(allowed, StringComparison.Ordinal) : name == allowed)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>When layer content is materialized.</summary>
public enum OciMaterialization
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>Unpack every layer completely before returning.</summary>
    Eager = 1,

    /// <summary>
    /// Fetch file content on first access through an <see cref="IBlobRangeSource"/> (eStargz, SOCI).
    /// <b>PLANNED</b>: currently fails with <c>MS-STORAGE-0013</c>.
    /// </summary>
    Lazy = 2,
}

/// <summary>Random-access reads of a remote blob, used by lazy materialization (PLANNED).</summary>
public interface IBlobRangeSource
{
    /// <summary>Reads up to <paramref name="destination"/>.Length bytes of <paramref name="blob"/> starting at <paramref name="offset"/>.</summary>
    /// <returns>The number of bytes read; zero at the end of the blob.</returns>
    ValueTask<int> ReadAsync(Digest blob, long offset, Memory<byte> destination, CancellationToken cancellationToken);
}

/// <summary>Options for <see cref="OciLayerStore.UnpackAsync"/>.</summary>
public sealed record OciUnpackOptions
{
    /// <summary><see cref="OciUnpackPolicy.FullOci"/>, eager, with diff ID verification.</summary>
    public static OciUnpackOptions Default { get; } = new();

    /// <summary>The unpack policy. Defaults to <see cref="OciUnpackPolicy.FullOci"/>.</summary>
    public OciUnpackPolicy Policy { get; init; } = OciUnpackPolicy.FullOci;

    /// <summary>Verify supplied <see cref="OciLayerDescriptor.DiffId"/> values (<c>MS-STORAGE-0003</c> on mismatch). Defaults to <see langword="true"/>.</summary>
    public bool VerifyDiffId { get; init; } = true;

    /// <summary>Materialization mode. Defaults to <see cref="OciMaterialization.Eager"/>.</summary>
    public OciMaterialization Materialization { get; init; } = OciMaterialization.Eager;

    /// <summary>The range source for <see cref="OciMaterialization.Lazy"/> (PLANNED).</summary>
    public IBlobRangeSource? RangeSource { get; init; }
}

/// <summary>One layer of an <see cref="UnpackedImage"/>.</summary>
/// <param name="Descriptor">The layer descriptor.</param>
/// <param name="DiffId">The verified or computed diff ID.</param>
/// <param name="ChainId">The chain ID of the stack up to and including this layer.</param>
/// <param name="Reused">Whether an existing committed snapshot was reused instead of unpacking.</param>
public sealed record UnpackedLayer(OciLayerDescriptor Descriptor, DiffId DiffId, ChainId ChainId, bool Reused);

/// <summary>The result of <see cref="OciLayerStore.UnpackAsync"/>; every chain snapshot is protected by the caller's lease.</summary>
/// <param name="ChainId">The chain ID of the whole stack.</param>
/// <param name="Layers">Per-layer results in order.</param>
public sealed record UnpackedImage(ChainId ChainId, IReadOnlyList<UnpackedLayer> Layers)
{
    /// <summary>The committed snapshot holding the top of the stack; pass it as a container parent.</summary>
    public SnapshotKey SnapshotKey => ChainId.SnapshotKey;
}

/// <summary>Options for <see cref="OciLayerStore.CommitAsync"/> and <see cref="OciLayerStore.ExportDiffAsync"/>.</summary>
public sealed record OciCommitOptions
{
    /// <summary>gzip at the default level.</summary>
    public static OciCommitOptions Default { get; } = new();

    /// <summary>The blob compression. Defaults to <see cref="OciCompression.Gzip"/>.</summary>
    public OciCompression Compression { get; init; } = OciCompression.Gzip;

    /// <summary>The zstd level (1-19). Defaults to 3.</summary>
    public int ZstdLevel { get; init; } = 3;

    internal void Validate()
    {
        _ = OciMediaTypes.ForCompression(Compression);
        ArgumentOutOfRangeException.ThrowIfLessThan(ZstdLevel, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ZstdLevel, 19);
    }
}

/// <summary>The result of <see cref="OciLayerStore.CommitAsync"/>.</summary>
/// <param name="Layer">The descriptor of the emitted blob, including its <see cref="OciLayerDescriptor.DiffId"/>.</param>
/// <param name="DiffId">The diff ID.</param>
/// <param name="ChainId">The chain ID of the committed snapshot.</param>
/// <param name="Reused">Whether an identical chain already existed and the container snapshot was discarded.</param>
public sealed record OciCommitResult(OciLayerDescriptor Layer, DiffId DiffId, ChainId ChainId, bool Reused);
