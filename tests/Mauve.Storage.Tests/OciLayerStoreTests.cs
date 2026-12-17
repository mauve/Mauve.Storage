using System.IO.Compression;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

public sealed class OciLayerStoreTests
{
    internal static OciUnpackPolicy PortablePolicy => StorageTestEnvironment.PreservesOwnership ? OciUnpackPolicy.FullOci : OciUnpackPolicy.FullOciRootless;

    internal static OciUnpackPolicy PortableStrict => OciUnpackPolicy.Strict;

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    [InlineData(StorageBackendKind.Reflink, OciCompression.Gzip)]
    [InlineData(StorageBackendKind.Reflink, OciCompression.Zstd)]
    [InlineData(StorageBackendKind.Overlay, OciCompression.Uncompressed)]
    [InlineData(StorageBackendKind.Overlay, OciCompression.Zstd)]
    public async Task Unpacks_a_layer_chain_and_reuses_existing_chains(StorageBackendKind backend, OciCompression compression)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var base_ = await new LayerBuilder().Directory("etc").File("etc/os-release", "base").File("etc/remove", "x").Directory("var").File("var/old", "o").BuildAsync(compression).ConfigureAwait(false);
        var top = await new LayerBuilder().File("etc/os-release", "top").Whiteout("etc/remove").Opaque("var").File("var/new", "n").BuildAsync(compression).ConfigureAwait(false);
        await IngestAsync(test, base_, top).ConfigureAwait(false);

        var image = await layers.UnpackAsync([base_.Descriptor, top.Descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false);
        var again = await layers.UnpackAsync([base_.Descriptor, top.Descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false);

        Assert.Equal(ChainId.Compute([base_.Descriptor.DiffId!.Value, top.Descriptor.DiffId!.Value])[1], image.ChainId);
        Assert.All(image.Layers, layer => Assert.False(layer.Reused));
        Assert.All(again.Layers, layer => Assert.True(layer.Reused));
        Assert.Equal(image.ChainId, again.ChainId);

        var container = await layers.CreateContainerAsync(SnapshotKey.Create("container"), image.ChainId, null, test.Lease).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var tree = await FlattenAsync(test, image.SnapshotKey).ConfigureAwait(false);
        Assert.Equal("top", tree["etc/os-release"]);
        Assert.False(tree.ContainsKey("etc/remove"));
        Assert.False(tree.ContainsKey("var/old"));
        Assert.Equal("n", tree["var/new"]);
        Assert.Equal(image.SnapshotKey, (await test.Store.Snapshots.StatAsync(container.Key).ConfigureAwait(false))!.Parent);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task Reused_chain_keeps_all_layer_blobs_leased_until_the_caller_releases_them()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var first = await new LayerBuilder().File("a", "first").BuildAsync().ConfigureAwait(false);
        var second = await new LayerBuilder().File("b", "second").BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, first, second).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var options = new OciUnpackOptions { Policy = PortablePolicy };
        var image = await layers.UnpackAsync([first.Descriptor, second.Descriptor], options, test.Lease).ConfigureAwait(false);
        var reuseLease = await test.Store.AcquireLeaseAsync().ConfigureAwait(false);
        await using var reuseLeaseScope = reuseLease.ConfigureAwait(false);

        var reused = await layers.UnpackAsync([first.Descriptor, second.Descriptor], options, reuseLease).ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var evictAll = new GcOptions { MinimumAge = TimeSpan.Zero, Eviction = new EvictionPolicy(0, 1) };
        _ = await test.Store.CollectGarbageAsync(evictAll).ConfigureAwait(false);

        Assert.All(reused.Layers, layer => Assert.True(layer.Reused));
        Assert.NotNull(await test.Store.Snapshots.StatAsync(image.SnapshotKey).ConfigureAwait(false));
        Assert.NotNull(await test.Store.Blobs.TryGetAsync(first.Descriptor.Digest).ConfigureAwait(false));
        Assert.NotNull(await test.Store.Blobs.TryGetAsync(second.Descriptor.Digest).ConfigureAwait(false));

        await reuseLease.DisposeAsync().ConfigureAwait(false);
        _ = await test.Store.CollectGarbageAsync(evictAll).ConfigureAwait(false);
        Assert.Null(await test.Store.Snapshots.StatAsync(image.SnapshotKey).ConfigureAwait(false));
        Assert.Null(await test.Store.Blobs.TryGetAsync(first.Descriptor.Digest).ConfigureAwait(false));
        Assert.Null(await test.Store.Blobs.TryGetAsync(second.Descriptor.Digest).ConfigureAwait(false));
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task Reused_chain_rejects_a_blob_removed_after_its_original_lease_ended()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("a", "valid").BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var options = new OciUnpackOptions { Policy = PortablePolicy };
        var image = await layers.UnpackAsync([layer.Descriptor], options, test.Lease).ConfigureAwait(false);
        var snapshotLease = await test.Store.AcquireLeaseAsync().ConfigureAwait(false);
        await using var snapshotLeaseScope = snapshotLease.ConfigureAwait(false);
        Assert.True(await test.Store.Snapshots.TryProtectAsync(image.SnapshotKey, snapshotLease).ConfigureAwait(false));
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        _ = await test.Store.CollectGarbageAsync(new GcOptions { MinimumAge = TimeSpan.Zero, Eviction = new EvictionPolicy(0, 1) }).ConfigureAwait(false);
        Assert.Null(await test.Store.Blobs.TryGetAsync(layer.Descriptor.Digest).ConfigureAwait(false));

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await layers.UnpackAsync([layer.Descriptor], options, snapshotLease).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.NotFound, error.Code);
        Assert.NotNull(await test.Store.Snapshots.StatAsync(image.SnapshotKey).ConfigureAwait(false));
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task Reused_chain_rejects_a_blob_whose_size_has_changed()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("a", "valid").BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var options = new OciUnpackOptions { Policy = PortablePolicy };
        var image = await layers.UnpackAsync([layer.Descriptor], options, test.Lease).ConfigureAwait(false);
        var path = Path.Combine(test.Directory, "store", "blobs", "sha256", layer.Descriptor.Digest.Hex);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await File.WriteAllBytesAsync(path, new byte[layer.Blob.Length + 1]).ConfigureAwait(false);

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await layers.UnpackAsync([layer.Descriptor], options, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.DigestMismatch, error.Code);
        Assert.NotNull(await test.Store.Snapshots.StatAsync(image.SnapshotKey).ConfigureAwait(false));
    }

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-012")]
    [InlineData(DigestAlgorithm.Sha256, true)]
    [InlineData(DigestAlgorithm.Sha256, false)]
    [InlineData(DigestAlgorithm.Sha512, true)]
    [InlineData(DigestAlgorithm.Sha512, false)]
    public async Task Unpack_rejects_a_same_sized_blob_with_a_changed_compressed_digest(DigestAlgorithm algorithm, bool verifyDiffId)
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("a", "valid").BuildAsync(OciCompression.Gzip).ConfigureAwait(false);
        var digest = Digest.Compute(layer.Blob, algorithm);
        var descriptor = layer.Descriptor with { Digest = digest };
        using var source = new MemoryStream(layer.Blob, writable: false);
        _ = await test.Store.Blobs.IngestAsync(digest, layer.Blob.Length, source, test.Lease).ConfigureAwait(false);
        var path = Path.Combine(test.Directory, "store", "blobs", digest.ToString().Split(':')[0], digest.Hex);
        var changed = layer.Blob.ToArray();
        changed[4] ^= 1;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await File.WriteAllBytesAsync(path, changed).ConfigureAwait(false);

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await new OciLayerStore(test.Store).UnpackAsync([descriptor],
                new OciUnpackOptions { Policy = PortablePolicy, VerifyDiffId = verifyDiffId }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.DigestMismatch, error.Code);
        Assert.Empty(await BlobStoreTests.ToListAsync(test.Store.Snapshots.ListAsync()).ConfigureAwait(false));
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-012")]
    public async Task Unpack_accepts_a_valid_sha512_compressed_blob()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("a", "valid").BuildAsync(OciCompression.Gzip).ConfigureAwait(false);
        var digest = Digest.Compute(layer.Blob, DigestAlgorithm.Sha512);
        var descriptor = layer.Descriptor with { Digest = digest };
        using var source = new MemoryStream(layer.Blob, writable: false);
        _ = await test.Store.Blobs.IngestAsync(digest, layer.Blob.Length, source, test.Lease).ConfigureAwait(false);

        var image = await new OciLayerStore(test.Store).UnpackAsync(
            [descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false);

        Assert.False(Assert.Single(image.Layers).Reused);
        Assert.Equal("valid", (await FlattenAsync(test, image.SnapshotKey).ConfigureAwait(false))["a"]);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-012")]
    public async Task Rejects_a_layer_whose_content_does_not_match_its_diff_id()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("a", "a").BuildAsync().ConfigureAwait(false);
        var forged = layer with { Descriptor = layer.Descriptor with { DiffId = new DiffId(Digest.Compute("other"u8)) } };
        await IngestAsync(test, forged).ConfigureAwait(false);

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await new OciLayerStore(test.Store).UnpackAsync([forged.Descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.DigestMismatch, error.Code);
        Assert.Empty(await BlobStoreTests.ToListAsync(test.Store.Snapshots.ListAsync()).ConfigureAwait(false));
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task A_permissively_unpacked_chain_cannot_bypass_strict_policy()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("unsafe:name", "x").BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        _ = await layers.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false);

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await layers.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = PortableStrict }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.LayerRejected, error.Code);
    }

    [Theory(Requires = StorageTestLane.Mapped)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    [InlineData(StorageBackendKind.Reflink)]
    [InlineData(StorageBackendKind.Overlay)]
    public async Task A_squashed_chain_is_not_reused_for_mapped_ownership(StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("owner", "original", 0x180, 4321).BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var squashed = await layers.UnpackAsync([layer.Descriptor],
            new OciUnpackOptions { Policy = OciUnpackPolicy.Strict }, test.Lease).ConfigureAwait(false);
        var preserving = OciUnpackPolicy.Strict with
        {
            Ownership = OwnershipMode.Preserve,
            IdShift = new OciIdShift(0, 65536),
        };

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await layers.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = preserving }, test.Lease)
                .ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.AlreadyExists, error.Code);
        var reader = await test.Store.Snapshots.OpenReaderAsync(squashed.SnapshotKey).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Assert.Equal("original"u8.ToArray(), reader.ReadFile("owner", 8));
        Assert.Equal((0U, 0U), (reader.Stat("owner")!.UserId, reader.Stat("owner")!.GroupId));
        _ = Assert.Single(await BlobStoreTests.ToListAsync(test.Store.Snapshots.ListAsync()).ConfigureAwait(false));
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-012")]
    public async Task A_cached_chain_cannot_hide_a_mismatched_compressed_layer()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var first = await new LayerBuilder().File("a", "first").BuildAsync().ConfigureAwait(false);
        var second = await new LayerBuilder().File("a", "other").BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, first, second).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        _ = await layers.UnpackAsync([first.Descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false);

        var forged = second.Descriptor with { DiffId = first.Descriptor.DiffId };
        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await layers.UnpackAsync([forged], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.DigestMismatch, error.Code);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task A_cached_chain_cannot_bypass_a_stricter_entry_limit()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("a", "x").File("b", "y").BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        _ = await layers.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false);
        var restricted = PortablePolicy with { Limits = OciLayerLimits.Default with { MaximumEntries = 1 } };

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await layers.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = restricted }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.LimitExceeded, error.Code);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task A_chain_without_provenance_is_not_reused_or_overwritten()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("a", "valid").BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);
        var chain = ChainId.Next(null, layer.Descriptor.DiffId!.Value);
        var active = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("legacy"), null, null, test.Lease).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions);
            await SnapshotStoreTests.WriteAsync(writer, "a", "untrusted").ConfigureAwait(false);
            writer.Complete();
            _ = await active.CommitAsync(chain.SnapshotKey).ConfigureAwait(false);
        }

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await new OciLayerStore(test.Store).UnpackAsync([layer.Descriptor],
                new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.AlreadyExists, error.Code);
        var tree = await FlattenAsync(test, chain.SnapshotKey).ConfigureAwait(false);
        Assert.Equal("untrusted", tree["a"]);
        _ = Assert.Single(await BlobStoreTests.ToListAsync(test.Store.Snapshots.ListAsync()).ConfigureAwait(false));
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-012")]
    public async Task Rejects_corrupted_compressed_content_with_a_stable_code()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        // A valid gzip header followed by a final deflate block of the reserved type 3.
        var garbage = new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03, 0x07, 0x00, 0x00, 0x00 };
        var descriptor = new OciLayerDescriptor(OciMediaTypes.LayerGzip, Digest.Compute(garbage), garbage.Length);
        _ = await test.Store.Blobs.IngestAsync(descriptor.Digest, garbage.Length, new MemoryStream(garbage), test.Lease).ConfigureAwait(false);

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await new OciLayerStore(test.Store).UnpackAsync([descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.DecompressionFailed, error.Code);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task Rejects_unsupported_media_types_and_missing_blobs()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var store = new OciLayerStore(test.Store);
        var layer = await new LayerBuilder().File("a", "a").BuildAsync().ConfigureAwait(false);

        var media = await Assert.ThrowsAsync<StorageException>(async () =>
            await store.UnpackAsync([layer.Descriptor with { MediaType = "application/x-unknown" }], null, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);
        var missing = await Assert.ThrowsAsync<StorageException>(async () =>
            await store.UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.LayerRejected, media.Code);
        Assert.Equal(StorageErrorCodes.NotFound, missing.Code);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-019")]
    public async Task Lazy_materialization_fails_closed()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("a", "a").BuildAsync().ConfigureAwait(false);

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await new OciLayerStore(test.Store).UnpackAsync([layer.Descriptor], new OciUnpackOptions { Materialization = OciMaterialization.Lazy }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.LazyMaterializationUnsupported, error.Code);
    }

    public static TheoryData<string> StrictRejections =>
    [
        "parent",
        "colon",
        "absolute-symlink-escape",
        "relative-symlink-escape",
        "device",
        "fifo",
        "hardlink-to-symlink",
        "symlink-parent",
    ];

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-011")]
    [MemberData(nameof(StrictRejections))]
    public async Task Strict_policy_rejects_unsafe_entries(string scenario)
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var builder = scenario switch
        {
            "parent" => new LayerBuilder().File("../escape", "x"),
            "colon" => new LayerBuilder().File("c:", "x"),
            "absolute-symlink-escape" => new LayerBuilder().Directory("a").Symlink("a/l", "/../../etc/shadow"),
            "relative-symlink-escape" => new LayerBuilder().Directory("a").Symlink("a/l", "../../x"),
            "device" => new LayerBuilder().Node("dev", TarEntryKind.CharacterDevice, 1, 3),
            "fifo" => new LayerBuilder().Node("pipe", TarEntryKind.Fifo),
            "hardlink-to-symlink" => new LayerBuilder().Symlink("s", "t").HardLink("h", "s"),
            "symlink-parent" => new LayerBuilder().Symlink("d", "e").Directory("e").File("d/f", "x"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        var layer = await builder.BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await new OciLayerStore(test.Store).UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = PortableStrict }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.LayerRejected, error.Code);
        Assert.Empty(await BlobStoreTests.ToListAsync(test.Store.Snapshots.ListAsync()).ConfigureAwait(false));
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-011")]
    public async Task Strict_policy_rewrites_contained_absolute_symlinks_and_masks_modes()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder()
            .Directory("usr").Directory("usr/bin").File("usr/bin/tool", "t", mode: 0xDED)
            .Directory("bin").Symlink("bin/tool", "/usr/bin/tool")
            .File("secret", "s", mode: 0x100)
            .BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);

        var image = await new OciLayerStore(test.Store).UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = PortableStrict }, test.Lease).ConfigureAwait(false);

        using var diff = await test.Store.Snapshots.OpenDiffAsync(image.SnapshotKey).ConfigureAwait(false);
        var changes = diff.EnumerateChanges().ToDictionary(change => change.Path, StringComparer.Ordinal);
        Assert.Equal("../usr/bin/tool", changes["bin/tool"].LinkTarget);
        Assert.Equal(0u, changes["usr/bin/tool"].Metadata!.Mode & 0xC00);
        Assert.Equal(0x1EDu, changes["usr/bin/tool"].Metadata!.Mode & 0xFFF);
        Assert.Equal(0x180u, changes["secret"].Metadata!.Mode & 0xFFF);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task Enforces_per_layer_limits()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("a", new string('a', 4096)).File("b", "b").BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);
        var policy = PortablePolicy with { Limits = OciLayerLimits.Default with { MaximumEntries = 1 } };

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await new OciLayerStore(test.Store).UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = policy }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.LimitExceeded, error.Code);
    }

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-013")]
    [InlineData(StorageBackendKind.Reflink, OciCompression.Gzip)]
    [InlineData(StorageBackendKind.Overlay, OciCompression.Zstd)]
    public async Task Commits_a_container_to_a_reusable_layer_and_blob(StorageBackendKind backend, OciCompression compression)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        await AssertCommitRoundTripAsync(test, () => TestStore.CreateAsync(backend), compression).ConfigureAwait(false);
    }

    /// <summary>
    /// The commit contract shared by every backend: a committed container becomes a reusable layer and a blob
    /// that replays to the same chain in a <paramref name="createFresh"/> store.
    /// </summary>
    internal static async Task AssertCommitRoundTripAsync(TestStore test, Func<ValueTask<TestStore>> createFresh, OciCompression compression)
    {
        var layers = new OciLayerStore(test.Store);
        var base_ = await new LayerBuilder().Directory("etc").File("etc/a", "a").File("etc/b", "b").BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, base_).ConfigureAwait(false);
        var image = await layers.UnpackAsync([base_.Descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false);

        OciCommitResult result;
        var container = await layers.CreateContainerAsync(SnapshotKey.Create("work"), image.ChainId, null, test.Lease).ConfigureAwait(false);
        await using (container.ConfigureAwait(false))
        {
            using (var writer = container.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "etc/a", "changed").ConfigureAwait(false);
                writer.Whiteout("etc/b");
                writer.Complete();
            }

            result = await layers.CommitAsync(container, new OciCommitOptions { Compression = compression }, test.Lease).ConfigureAwait(false);
        }

        Assert.False(result.Reused);
        Assert.Equal(OciMediaTypes.ForCompression(compression), result.Layer.MediaType);
        Assert.Equal(ChainId.Next(image.ChainId, result.DiffId), result.ChainId);
        Assert.NotNull(await test.Store.Snapshots.StatAsync(result.ChainId.SnapshotKey).ConfigureAwait(false));

        var tar = await DecompressAsync(test, result.Layer.Digest, compression).ConfigureAwait(false);
        Assert.Equal(result.DiffId.Digest, Digest.Compute(tar));
        var names = await TarNamesAsync(tar).ConfigureAwait(false);
        Assert.Contains("etc/a", names);
        Assert.Contains("etc/.wh.b", names);

        var fresh = await createFresh().ConfigureAwait(false);
        await using var freshScope = fresh.ConfigureAwait(false);
        _ = await fresh.Store.Blobs.IngestAsync(base_.Descriptor.Digest, base_.Blob.Length, new MemoryStream(base_.Blob), fresh.Lease).ConfigureAwait(false);
        var blob = await test.Store.Blobs.OpenReadAsync(result.Layer.Digest).ConfigureAwait(false);
        await using (blob.ConfigureAwait(false))
        {
            _ = await fresh.Store.Blobs.IngestAsync(result.Layer.Digest, result.Layer.Size, blob, fresh.Lease).ConfigureAwait(false);
        }

        var replayed = await new OciLayerStore(fresh.Store).UnpackAsync([base_.Descriptor, result.Layer], new OciUnpackOptions { Policy = PortablePolicy }, fresh.Lease).ConfigureAwait(false);
        Assert.Equal(result.ChainId, replayed.ChainId);
        var tree = await FlattenAsync(fresh, replayed.SnapshotKey).ConfigureAwait(false);
        Assert.Equal("changed", tree["etc/a"]);
        Assert.False(tree.ContainsKey("etc/b"));
    }

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    [InlineData("trusted.secret")]
    [InlineData("user.overlay.opaque")]
    [InlineData("security.selinux")]
    public async Task Extended_attributes_outside_the_allow_list_are_rejected_by_default(string attribute)
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("f", "x", attributes: [(attribute, "v"u8.ToArray())]).BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await new OciLayerStore(test.Store).UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.Equal(StorageErrorCodes.LayerRejected, error.Code);
        Assert.Empty(await BlobStoreTests.ToListAsync(test.Store.Snapshots.ListAsync()).ConfigureAwait(false));
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task Disallowed_extended_attributes_can_be_dropped_and_exact_allow_list_entries_are_not_prefixes()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder()
            .File("f", "x", attributes: [("user.exact", "1"u8.ToArray()), ("user.exactly", "2"u8.ToArray()), ("user.overlay.redirect", "3"u8.ToArray()), ("trusted.secret", "4"u8.ToArray())])
            .BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);
        var policy = PortablePolicy with { AllowedExtendedAttributes = ["user.exact", "user.overlay."], DropDisallowedExtendedAttributes = true };

        var image = await new OciLayerStore(test.Store).UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = policy }, test.Lease).ConfigureAwait(false);

        var attributes = await AttributesAsync(test, image.SnapshotKey, "f").ConfigureAwait(false);
        Assert.Equal(["user.exact"], attributes.Keys);
        Assert.Equal("1"u8.ToArray(), attributes["user.exact"]);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task Full_fidelity_keeps_what_the_strict_profile_strips()
    {
        var layer = await new LayerBuilder()
            .Directory("usr").File("usr/target", "t", mode: 0xDED, attributes: [("user.origin", "layer"u8.ToArray())])
            .Symlink("link", "/usr/target")
            .BuildAsync().ConfigureAwait(false);

        var full = await UnpackChangesAsync(layer, PortablePolicy).ConfigureAwait(false);
        var strict = await UnpackChangesAsync(layer, PortableStrict).ConfigureAwait(false);

        Assert.Equal(0xDEDu, full["usr/target"].Metadata!.Mode & 0xFFF);
        Assert.Equal("layer"u8.ToArray(), full["usr/target"].Metadata!.ExtendedAttributes.Single(pair => pair.Key == "user.origin").Value);
        Assert.Equal("/usr/target", full["link"].LinkTarget);
        Assert.Equal(0x1EDu, strict["usr/target"].Metadata!.Mode & 0xFFF);
        Assert.DoesNotContain(strict["usr/target"].Metadata!.ExtendedAttributes, pair => pair.Key == "user.origin");
        Assert.Equal("usr/target", strict["link"].LinkTarget);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public void Id_shifts_map_into_the_host_range_and_reject_ids_outside_it()
    {
        var shift = new OciIdShift(100_000, 65_536);

        Assert.Equal(100_000u, shift.Map(0, "root"));
        Assert.Equal(165_535u, shift.Map(65_535, "last"));
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(() => shift.Map(65_536, "outside")).Code);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(() => new OciIdShift(uint.MaxValue, 2).Map(1, "overflow")).Code);
        _ = Assert.Throws<ArgumentException>(() => (OciUnpackPolicy.FullOci with { IdShift = shift, Ownership = OwnershipMode.Squash }).Validate());
        _ = Assert.Throws<ArgumentException>(() => (OciUnpackPolicy.FullOci with { Symlinks = OciSymlinkPolicy.Contain }).Validate());
        OciUnpackPolicy.FullOci.Validate();
        OciUnpackPolicy.Strict.Validate();
    }

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-013")]
    [InlineData(StorageBackendKind.Reflink)]
    [InlineData(StorageBackendKind.Overlay)]
    public async Task Exports_a_snapshot_diff_as_a_deterministic_layer(StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        await AssertExportDiffAsync(test).ConfigureAwait(false);
    }

    /// <summary>The diff export contract shared by every backend.</summary>
    internal static async Task AssertExportDiffAsync(TestStore test)
    {
        var layers = new OciLayerStore(test.Store);
        var base_ = await new LayerBuilder().Directory("etc").File("etc/a", "a").File("etc/b", "b").BuildAsync().ConfigureAwait(false);
        await IngestAsync(test, base_).ConfigureAwait(false);
        var image = await layers.UnpackAsync([base_.Descriptor], new OciUnpackOptions { Policy = PortablePolicy }, test.Lease).ConfigureAwait(false);
        var key = SnapshotKey.Create("export/child");
        var child = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("export/build"), image.SnapshotKey, null, test.Lease).ConfigureAwait(false);
        await using (child.ConfigureAwait(false))
        {
            using (var writer = child.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "etc/a", "changed").ConfigureAwait(false);
                writer.Whiteout("etc/b");
                writer.Complete();
            }

            _ = await child.CommitAsync(key).ConfigureAwait(false);
        }

        var options = new OciCommitOptions { Compression = OciCompression.Uncompressed };
        using var first = new MemoryStream();
        using var second = new MemoryStream();
        var descriptor = await layers.ExportDiffAsync(key, first, options).ConfigureAwait(false);
        var again = await layers.ExportDiffAsync(key, second, options).ConfigureAwait(false);

        Assert.Equal(first.ToArray(), second.ToArray());
        Assert.Equal(descriptor, again);
        Assert.Equal(OciMediaTypes.ForCompression(OciCompression.Uncompressed), descriptor.MediaType);
        Assert.Equal(Digest.Compute(first.ToArray()), descriptor.Digest);
        Assert.Equal(descriptor.Digest, descriptor.DiffId!.Value.Digest);
        Assert.Equal(first.Length, descriptor.Size);
        var names = await TarNamesAsync(first.ToArray()).ConfigureAwait(false);
        Assert.Contains("etc/a", names);
        Assert.Contains("etc/.wh.b", names);
        Assert.DoesNotContain("etc/b", names);
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-013")]
    public async Task Reserved_keys_are_rejected_for_containers()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);

        _ = await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await new OciLayerStore(test.Store).CreateContainerAsync(SnapshotKey.Create("oci/mine"), null, null, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);
    }

    internal static async Task IngestAsync(TestStore test, params LayerBuilder.Layer[] layers)
    {
        foreach (var layer in layers)
        {
            _ = await test.Store.Blobs.IngestAsync(layer.Descriptor.Digest, layer.Blob.Length, new MemoryStream(layer.Blob), test.Lease).ConfigureAwait(false);
        }
    }

    /// <summary>Replays every layer diff from the base to <paramref name="key"/> into a path → content map.</summary>
    internal static async Task<Dictionary<string, string?>> FlattenAsync(TestStore test, SnapshotKey key)
    {
        var chain = new List<SnapshotKey>();
        for (SnapshotKey? current = key; current is { } value;)
        {
            chain.Add(value);
            current = (await test.Store.Snapshots.StatAsync(value).ConfigureAwait(false))!.Parent;
        }

        chain.Reverse();
        var tree = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var snapshot in chain)
        {
            using var diff = await test.Store.Snapshots.OpenDiffAsync(snapshot).ConfigureAwait(false);
            foreach (var change in diff.EnumerateChanges())
            {
                if (change.Kind is SnapshotChangeKind.Delete or SnapshotChangeKind.Opaque)
                {
                    var prefix = change.Path + "/";
                    foreach (var path in tree.Keys.Where(path => path.StartsWith(prefix, StringComparison.Ordinal) || (change.Kind == SnapshotChangeKind.Delete && path == change.Path)).ToList())
                    {
                        _ = tree.Remove(path);
                    }

                    continue;
                }

                if (change.Type == SnapshotEntryType.RegularFile)
                {
                    using var reader = new StreamReader(diff.OpenContent(change));
                    tree[change.Path] = await reader.ReadToEndAsync().ConfigureAwait(false);
                }
                else
                {
                    tree[change.Path] = null;
                }
            }
        }

        return tree;
    }

    private static async Task<Dictionary<string, SnapshotChange>> UnpackChangesAsync(LayerBuilder.Layer layer, OciUnpackPolicy policy)
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        await IngestAsync(test, layer).ConfigureAwait(false);
        var image = await new OciLayerStore(test.Store).UnpackAsync([layer.Descriptor], new OciUnpackOptions { Policy = policy }, test.Lease).ConfigureAwait(false);
        using var diff = await test.Store.Snapshots.OpenDiffAsync(image.SnapshotKey).ConfigureAwait(false);
        return diff.EnumerateChanges().ToDictionary(change => change.Path, StringComparer.Ordinal);
    }

    private static async Task<Dictionary<string, byte[]>> AttributesAsync(TestStore test, SnapshotKey key, string path)
    {
        using var diff = await test.Store.Snapshots.OpenDiffAsync(key).ConfigureAwait(false);
        var change = diff.EnumerateChanges().Single(change => change.Path == path);
        return change.Metadata!.ExtendedAttributes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    private static async Task<byte[]> DecompressAsync(TestStore test, Digest digest, OciCompression compression)
    {
        var blob = await test.Store.Blobs.OpenReadAsync(digest).ConfigureAwait(false);
        await using var blobScope = blob.ConfigureAwait(false);
        Stream decoded = compression == OciCompression.Zstd ? new ZstdDecompressionStream(blob) : new GZipStream(blob, CompressionMode.Decompress);
        await using var decodedScope = decoded.ConfigureAwait(false);
        using var output = new MemoryStream();
        await decoded.CopyToAsync(output).ConfigureAwait(false);
        return output.ToArray();
    }

    private static async Task<List<string>> TarNamesAsync(byte[] tar)
    {
        var reader = new TarStreamReader(new MemoryStream(tar), 4096);
        var names = new List<string>();
        while (await reader.NextAsync(CancellationToken.None).ConfigureAwait(false) is { } header)
        {
            names.Add(header.Name.TrimEnd('/'));
        }

        return names;
    }
}
