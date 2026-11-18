using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

namespace Mauve.Storage.Oci;

/// <summary>
/// OCI layers on top of a <see cref="StorageStore"/>: unpacks layer blobs into committed snapshots shared
/// by <see cref="ChainId"/>, creates writable container snapshots on top of them, and commits containers
/// back to OCI layer blobs.
/// </summary>
/// <remarks>
/// <para>Typical use:</para>
/// <code>
/// await using var store = await StorageStore.OpenAsync(new StorageStoreOptions(root) { BackendFactories = [OverlayBackend.Factory] });
/// await using var lease = await store.AcquireLeaseAsync();
/// var layers = new OciLayerStore(store);
/// // ingest each layer blob with store.Blobs.IngestAsync(...) first
/// var image = await layers.UnpackAsync(descriptors, OciUnpackOptions.Default, lease);
/// await using var container = await layers.CreateContainerAsync(SnapshotKey.Create("app/1"), image.ChainId, null, lease);
/// var plan = container.GetMountPlan(); // or container.MountAsync(target)
/// </code>
/// <para>Snapshot keys starting with <c>oci/</c> are reserved for this type.</para>
/// </remarks>
public sealed class OciLayerStore
{
    private const string ReservedPrefix = "oci/";
    private const int TarPathBytesPerCharacter = 4;

    /// <summary>Creates a layer store over <paramref name="store"/>; it does not own the store.</summary>
    public OciLayerStore(StorageStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        Store = store;
    }

    /// <summary>The underlying store.</summary>
    public StorageStore Store { get; }

    /// <summary>
    /// Ensures a committed snapshot exists for every prefix of <paramref name="layers"/> (base layer first),
    /// reusing snapshots by chain ID and unpacking only what is missing. Every chain snapshot and layer blob
    /// is added to <paramref name="lease"/>.
    /// </summary>
    /// <remarks>
    /// Leases prevent coordinated garbage collection; they do not authenticate or protect store contents
    /// from uncoordinated mutation. The caller must trust and protect the store contents.
    /// </remarks>
    /// <exception cref="StorageException">
    /// A blob is missing (<c>MS-STORAGE-0004</c>), a size or diff ID does not match (<c>MS-STORAGE-0003</c>), the
    /// layer violates the policy (<c>MS-STORAGE-0007</c>) or its limits (<c>MS-STORAGE-0008</c>), decompression
    /// fails (<c>MS-STORAGE-0017</c>), or lazy materialization was requested (<c>MS-STORAGE-0013</c>).
    /// </exception>
    public async ValueTask<UnpackedImage> UnpackAsync(IReadOnlyList<OciLayerDescriptor> layers, OciUnpackOptions? options, Lease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(lease);
        options ??= OciUnpackOptions.Default;
        ArgumentNullException.ThrowIfNull(options.Policy);
        ArgumentNullException.ThrowIfNull(options.Policy.AllowedExtendedAttributes);
        options = options with
        {
            Policy = options.Policy with
            {
                AllowedExtendedAttributes = Array.AsReadOnly(options.Policy.AllowedExtendedAttributes.ToArray())
            }
        };
        options.Policy.Validate();
        switch (options.Materialization)
        {
            case OciMaterialization.Eager:
                break;
            case OciMaterialization.Lazy:
                throw new StorageException(StorageErrorCodes.LazyMaterializationUnsupported, "lazy layer materialization is not implemented");
            case OciMaterialization.None:
            default:
                throw new ArgumentException("The materialization mode is not specified.", nameof(options));
        }

        if (layers.Count == 0)
        {
            throw new ArgumentException("At least one layer is required.", nameof(layers));
        }

        foreach (var layer in layers)
        {
            ArgumentNullException.ThrowIfNull(layer, nameof(layers));
            layer.Digest.ThrowIfInvalid(nameof(layers));
            if (!OciMediaTypes.TryGetCompression(layer.MediaType, out _))
            {
                throw new StorageException(StorageErrorCodes.LayerRejected, $"unsupported layer media type '{Bounded(layer.MediaType)}'");
            }
        }

        var results = new List<UnpackedLayer>(layers.Count);
        ChainId? parent = null;
        string? parentProvenance = null;
        foreach (var layer in layers)
        {
            var provenance = CalculateProvenance(parentProvenance, layer, options);
            var result = await UnpackLayerAsync(layer, parent, provenance, options, lease, cancellationToken).ConfigureAwait(false);
            results.Add(result);
            parent = result.ChainId;
            parentProvenance = provenance;
        }

        return new UnpackedImage(results[^1].ChainId, results);
    }

    /// <summary>
    /// Prepares a writable container snapshot <paramref name="key"/> on top of chain <paramref name="parent"/>
    /// (an empty root when <see langword="null"/>). Disposing it without <see cref="CommitAsync"/> removes it.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="key"/> uses the reserved <c>oci/</c> prefix.</exception>
    public ValueTask<ActiveSnapshot> CreateContainerAsync(SnapshotKey key, ChainId? parent, PrepareOptions? options, Lease lease, CancellationToken cancellationToken = default)
    {
        if (key.Value.StartsWith(ReservedPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("Snapshot keys starting with 'oci/' are reserved.", nameof(key));
        }

        return Store.Snapshots.PrepareAsync(key, parent?.SnapshotKey, options, lease, cancellationToken);
    }

    /// <summary>
    /// Emits the changes of <paramref name="container"/> as an OCI layer blob (added to <paramref name="lease"/>)
    /// and commits the container as the chain snapshot of its parent plus that layer. When the chain already
    /// exists the container is removed and the existing snapshot is protected instead. Either way the container
    /// is no longer active afterwards.
    /// </summary>
    /// <exception cref="StorageException">The container's parent is not an OCI chain snapshot (<c>MS-STORAGE-0002</c>).</exception>
    public async ValueTask<OciCommitResult> CommitAsync(ActiveSnapshot container, OciCommitOptions? options, Lease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(lease);
        options ??= OciCommitOptions.Default;
        options.Validate();
        ChainId? parent = null;
        if (container.Parent is { } parentKey)
        {
            parent = ChainId.TryFromSnapshotKey(parentKey, out var parentChain)
                ? parentChain
                : throw new StorageException(StorageErrorCodes.Unsupported, $"container '{container.Key}' does not have an OCI chain snapshot as parent");
        }

        BlobInfo blob;
        DiffId diffId;
        var writer = await Store.Blobs.CreateWriterAsync(DigestAlgorithm.Sha256, cancellationToken).ConfigureAwait(false);
        await using (writer.ConfigureAwait(false))
        {
            using var diff = container.OpenDiff();
            diffId = await WriteLayerAsync(diff, writer, options, cancellationToken).ConfigureAwait(false);
            blob = await writer.CommitAsync(lease, cancellationToken).ConfigureAwait(false);
        }

        var chain = ChainId.Next(parent, diffId);
        var descriptor = new OciLayerDescriptor(OciMediaTypes.ForCompression(options.Compression), blob.Digest, blob.Size) { DiffId = diffId };
        var reused = !await TryCommitAsync(container, chain, null, lease, cancellationToken).ConfigureAwait(false);
        return new OciCommitResult(descriptor, diffId, chain, reused);
    }

    /// <summary>
    /// Writes the changes of active or committed snapshot <paramref name="key"/> relative to its parent to
    /// <paramref name="destination"/> as a deterministic OCI layer (whiteouts for deletions, opaque markers for
    /// replaced directories). Root directory metadata is not exported.
    /// </summary>
    /// <returns>The descriptor of the written layer, including its diff ID.</returns>
    public async ValueTask<OciLayerDescriptor> ExportDiffAsync(SnapshotKey key, Stream destination, OciCommitOptions? options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        options ??= OciCommitOptions.Default;
        options.Validate();
        using var diff = await Store.Snapshots.OpenDiffAsync(key, cancellationToken).ConfigureAwait(false);
        using var output = new HashingWriteStream(destination);
        var diffId = await WriteLayerAsync(diff, output, options, cancellationToken).ConfigureAwait(false);
        return new OciLayerDescriptor(OciMediaTypes.ForCompression(options.Compression), output.GetDigest(), output.BytesWritten) { DiffId = diffId };
    }

    private static string Bounded(string? value) =>
        value is null ? string.Empty : value.Length <= 256 ? value : string.Concat(value.AsSpan(0, 256), "...");

    private static async ValueTask<DiffId> WriteLayerAsync(SnapshotDiff diff, Stream destination, OciCommitOptions options, CancellationToken cancellationToken)
    {
        Stream? compressor = options.Compression switch
        {
            OciCompression.Uncompressed => null,
            OciCompression.Gzip => new GZipStream(destination, CompressionLevel.Optimal, leaveOpen: true),
            OciCompression.Zstd => new ZstdCompressionStream(destination, options.ZstdLevel, leaveOpen: true),
            OciCompression.None => throw new ArgumentOutOfRangeException(nameof(options)),
            _ => throw new ArgumentOutOfRangeException(nameof(options)),
        };
        try
        {
            DiffId diffId;
            using (var hashing = new HashingWriteStream(compressor ?? destination))
            {
                var tar = new TarStreamWriter(hashing);
                foreach (var change in diff.EnumerateChanges(cancellationToken))
                {
                    await WriteChangeAsync(tar, diff, change, cancellationToken).ConfigureAwait(false);
                }

                await tar.FinishAsync(cancellationToken).ConfigureAwait(false);
                diffId = new DiffId(hashing.GetDigest());
            }

            switch (compressor)
            {
                case ZstdCompressionStream zstd:
                    await zstd.FinishAsync(cancellationToken).ConfigureAwait(false);
                    break;
                case GZipStream gzip:
                    await gzip.DisposeAsync().ConfigureAwait(false);
                    break;
                default:
                    break;
            }

            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            return diffId;
        }
        finally
        {
            if (compressor != null)
            {
                await compressor.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async ValueTask WriteChangeAsync(TarStreamWriter tar, SnapshotDiff diff, SnapshotChange change, CancellationToken cancellationToken)
    {
        var header = new TarHeader();
        switch (change.Kind)
        {
            case SnapshotChangeKind.Delete:
                header.Name = WhiteoutName(change.Path);
                header.Kind = TarEntryKind.RegularFile;
                break;
            case SnapshotChangeKind.Opaque:
                header.Name = change.Path.Length == 0 ? ".wh..wh..opq" : change.Path + "/.wh..wh..opq";
                header.Kind = TarEntryKind.RegularFile;
                break;
            case SnapshotChangeKind.Upsert:
                if (change.Path.Length == 0)
                {
                    return;
                }

                var metadata = change.Metadata ?? throw new InvalidOperationException("An upsert carries metadata.");
                header.Name = change.Path;
                header.Kind = change.Type switch
                {
                    SnapshotEntryType.Directory => TarEntryKind.Directory,
                    SnapshotEntryType.RegularFile => TarEntryKind.RegularFile,
                    SnapshotEntryType.Symlink => TarEntryKind.Symlink,
                    SnapshotEntryType.HardLink => TarEntryKind.HardLink,
                    SnapshotEntryType.CharacterDevice => TarEntryKind.CharacterDevice,
                    SnapshotEntryType.BlockDevice => TarEntryKind.BlockDevice,
                    SnapshotEntryType.Fifo => TarEntryKind.Fifo,
                    SnapshotEntryType.None => throw new InvalidOperationException("An upsert carries an entry type."),
                    _ => throw new InvalidOperationException("An upsert carries an entry type."),
                };
                header.Mode = metadata.Mode;
                header.UserId = metadata.UserId;
                header.GroupId = metadata.GroupId;
                header.ModifiedTime = metadata.ModifiedTime;
                header.LinkName = change.LinkTarget ?? string.Empty;
                header.DeviceMajor = change.DeviceMajor;
                header.DeviceMinor = change.DeviceMinor;
                header.ExtendedAttributes.AddRange(metadata.ExtendedAttributes);
                if (header.Kind == TarEntryKind.RegularFile && change.Size > 0)
                {
                    header.Size = change.Size;
                    var content = diff.OpenContent(change);
                    await using var contentScope = content.ConfigureAwait(false);
                    await tar.WriteAsync(header, content, cancellationToken).ConfigureAwait(false);
                    return;
                }

                break;
            case SnapshotChangeKind.None:
            default:
                throw new InvalidOperationException("Unknown change kind.");
        }

        await tar.WriteAsync(header, null, cancellationToken).ConfigureAwait(false);
    }

    private static string WhiteoutName(string path)
    {
        var separator = path.LastIndexOf('/');
        return separator < 0 ? ".wh." + path : string.Concat(path.AsSpan(0, separator + 1), ".wh.", path.AsSpan(separator + 1));
    }

    private async ValueTask<UnpackedLayer> UnpackLayerAsync(OciLayerDescriptor layer, ChainId? parent, string provenance, OciUnpackOptions options, Lease lease, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (layer.DiffId is { } known)
            {
                var knownChain = ChainId.Next(parent, known);
                if (await Store.Snapshots.TryProtectAsync(knownChain.SnapshotKey, lease, cancellationToken).ConfigureAwait(false) &&
                    Store.Snapshots.ReadOciUnpackProvenance(knownChain.SnapshotKey, cancellationToken) == provenance)
                {
                    await ProtectLayerBlobAsync(layer, lease, cancellationToken).ConfigureAwait(false);
                    StorageMetrics.RecordLayerUnpack("reused", TimeSpan.Zero);
                    return new UnpackedLayer(layer, known, knownChain, Reused: true);
                }
            }

            var result = await UnpackNewAsync(layer, parent, provenance, options, lease, started, cancellationToken).ConfigureAwait(false);
            StorageMetrics.RecordLayerUnpack(result.Reused ? "reused" : "unpacked", Stopwatch.GetElapsedTime(started));
            return result;
        }
        catch (StorageException exception)
        {
            StorageMetrics.RecordLayerUnpack(exception.Code, TimeSpan.Zero);
            throw;
        }
    }

    private async ValueTask<UnpackedLayer> UnpackNewAsync(OciLayerDescriptor layer, ChainId? parent, string provenance, OciUnpackOptions options, Lease lease, long started, CancellationToken cancellationToken)
    {
        var limits = options.Policy.Limits;
        if (layer.Size > limits.MaximumCompressedBytes)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, $"layer {layer.Digest} is larger than {limits.MaximumCompressedBytes} bytes");
        }

        await ProtectLayerBlobAsync(layer, lease, cancellationToken).ConfigureAwait(false);
        var temporaryKey = SnapshotKey.Create("oci/unpack/" + Guid.NewGuid().ToString("N"));
        var prepareOptions = new PrepareOptions { OciUnpackProvenance = provenance };
        var active = await Store.Snapshots.PrepareAsync(temporaryKey, parent?.SnapshotKey, prepareOptions, lease, cancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            var (diffId, entries, bytes) = await ApplyAsync(active, layer, options.Policy, cancellationToken).ConfigureAwait(false);
            if (options.VerifyDiffId && layer.DiffId is { } expected && expected != diffId)
            {
                throw new StorageException(StorageErrorCodes.DigestMismatch, $"layer {layer.Digest} has diff ID {diffId}, the image configuration says {expected}");
            }

            var chain = ChainId.Next(parent, diffId);
            var unpacked = await TryCommitAsync(active, chain, provenance, lease, cancellationToken).ConfigureAwait(false);
            if (unpacked)
            {
                var digest = layer.Digest.ToString();
                var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                StorageLog.LayerUnpacked(Store.Logger, digest, chain.SnapshotKey.Value, entries, bytes, elapsed);
            }

            return new UnpackedLayer(layer, diffId, chain, Reused: !unpacked);
        }
    }

    private async ValueTask ProtectLayerBlobAsync(OciLayerDescriptor layer, Lease lease, CancellationToken cancellationToken)
    {
        var blob = await Store.Blobs.TryProtectAsync(layer.Digest, lease, cancellationToken).ConfigureAwait(false) ??
            throw new StorageException(StorageErrorCodes.NotFound, $"layer blob {layer.Digest} is not in the blob store");
        if (blob.Size != layer.Size)
        {
            throw new StorageException(StorageErrorCodes.DigestMismatch, $"layer blob {layer.Digest} is {blob.Size} bytes, the descriptor says {layer.Size}");
        }
    }

    /// <summary>Commits <paramref name="active"/> as <paramref name="chain"/>, or removes it when the chain exists.</summary>
    /// <returns><see langword="true"/> when <paramref name="active"/> was committed.</returns>
    private async ValueTask<bool> TryCommitAsync(ActiveSnapshot active, ChainId chain, string? provenance, Lease lease, CancellationToken cancellationToken)
    {
        if (!await Store.Snapshots.TryProtectAsync(chain.SnapshotKey, lease, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                _ = await active.CommitAsync(chain.SnapshotKey, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (StorageException exception) when (exception.Code == StorageErrorCodes.AlreadyExists)
            {
                // A concurrent unpack committed the same chain first.
                if (!await Store.Snapshots.TryProtectAsync(chain.SnapshotKey, lease, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }
            }
        }

        if (provenance is null || Store.Snapshots.ReadOciUnpackProvenance(chain.SnapshotKey, cancellationToken) != provenance)
        {
            throw new StorageException(StorageErrorCodes.AlreadyExists,
                $"chain '{chain}' exists without matching OCI unpack provenance");
        }

        await active.DisposeAsync().ConfigureAwait(false);
        return false;
    }

    private static string CalculateProvenance(string? parent, OciLayerDescriptor layer, OciUnpackOptions options)
    {
        var policy = options.Policy;
        using var output = new HashingWriteStream(Stream.Null);
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartArray();
            json.WriteStringValue("mauve-oci-unpack-v1");
            json.WriteStringValue(parent);
            json.WriteStringValue(layer.MediaType);
            json.WriteStringValue(layer.Digest.ToString());
            json.WriteNumberValue(layer.Size);
            json.WriteStringValue(layer.DiffId?.ToString());
            json.WriteBooleanValue(options.VerifyDiffId);
            json.WriteNumberValue((int)policy.Ownership);
            if (policy.IdShift is { } shift)
            {
                json.WriteNumberValue(shift.HostBase);
                json.WriteNumberValue(shift.Count);
            }
            else
            {
                json.WriteNullValue();
                json.WriteNullValue();
            }

            json.WriteNumberValue(policy.ModeMask);
            json.WriteBooleanValue(policy.ForceOwnerAccess);
            json.WriteBooleanValue(policy.AllowDeviceNodes);
            json.WriteBooleanValue(policy.AllowFifos);
            json.WriteStartArray();
            foreach (var attribute in policy.AllowedExtendedAttributes)
            {
                json.WriteStringValue(attribute);
            }

            json.WriteEndArray();
            json.WriteBooleanValue(policy.DropDisallowedExtendedAttributes);
            json.WriteBooleanValue(policy.RejectUnsafeNames);
            json.WriteNumberValue((int)policy.Symlinks);
            json.WriteNumberValue((int)policy.ParentSymlinks);
            json.WriteBooleanValue(policy.HardLinksToRegularFilesOnly);
            json.WriteNumberValue(policy.Limits.MaximumCompressedBytes);
            json.WriteNumberValue(policy.Limits.MaximumExpandedBytes);
            json.WriteNumberValue(policy.Limits.MaximumFileBytes);
            json.WriteNumberValue(policy.Limits.MaximumEntries);
            json.WriteNumberValue(policy.Limits.MaximumPathCharacters);
            json.WriteEndArray();
            json.Flush();
        }

        return output.GetDigest().ToString();
    }

    private async ValueTask<(DiffId DiffId, long Entries, long Bytes)> ApplyAsync(ActiveSnapshot active, OciLayerDescriptor layer, OciUnpackPolicy policy, CancellationToken cancellationToken)
    {
        _ = OciMediaTypes.TryGetCompression(layer.MediaType, out var compression);
        var blob = await Store.Blobs.OpenReadAsync(layer.Digest, cancellationToken).ConfigureAwait(false);
        using var compressed = new MeteredReadStream(blob, policy.Limits.MaximumCompressedBytes, "the compressed layer",
            hash: true, leaveOpen: false, hashAlgorithm: layer.Digest.Algorithm);
        using var decompressed = OpenDecompression(compressed, compression);
        using var tar = new MeteredReadStream(decompressed, policy.Limits.MaximumExpandedBytes, "the expanded layer", hash: true, leaveOpen: true);
        using var writer = active.OpenWriter(new SnapshotWriterOptions { Ownership = policy.Ownership, ParentSymlinks = policy.ParentSymlinks });
        var reader = new TarStreamReader(tar, policy.Limits.MaximumPathCharacters * TarPathBytesPerCharacter);
        var applier = new OciLayerApplier(writer, policy, Store.Logger);
        try
        {
            await applier.ApplyAsync(reader, cancellationToken).ConfigureAwait(false);
            await reader.DrainAsync(cancellationToken).ConfigureAwait(false);
            await compressed.CopyToAsync(Stream.Null, 64 * 1024, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            throw new StorageException(StorageErrorCodes.DecompressionFailed, $"layer {layer.Digest} could not be decompressed", 0, exception);
        }

        if (compressed.BytesRead != layer.Size || compressed.GetDigest() != layer.Digest)
        {
            throw new StorageException(StorageErrorCodes.DigestMismatch, $"layer blob {layer.Digest} did not match its descriptor while unpacking");
        }

        writer.Complete();
        return (new DiffId(tar.GetDigest()), applier.Entries, applier.ContentBytes);
    }

    private static Stream OpenDecompression(Stream blob, OciCompression compression) => compression switch
    {
        OciCompression.Uncompressed => blob,
        OciCompression.Gzip => new GZipStream(blob, CompressionMode.Decompress, leaveOpen: false),
        OciCompression.Zstd => new ZstdDecompressionStream(blob),
        OciCompression.None => throw new ArgumentOutOfRangeException(nameof(compression)),
        _ => throw new ArgumentOutOfRangeException(nameof(compression)),
    };
}
