using System.Formats.Tar;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

/// <summary>
/// Mapped-rootless evidence (<c>MAUVE_STORAGE_MAPPED_TESTS=1</c> as uid 0 inside a user namespace whose map
/// includes subordinate ranges, see <c>eng/run-in-mapped-userns.sh</c>): nonzero image ownership and
/// restrictive modes survive unpack and clone, and a store cannot be reopened under another identity.
/// </summary>
[TestClass]
public sealed class MappedStorageTests
{
    [TestMethod(Requires = StorageTestLane.Mapped)]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-016 Rootless operation")]
    public async Task Nonzero_ownership_and_restrictive_modes_survive_unpack_and_clone()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var first = await new LayerBuilder()
            .Directory("data", 0x1C0).File("data/secret", "s3cret", 0x180, 4321).File("plain", "p", 0x1A4, 1000)
            .BuildAsync().ConfigureAwait(false);
        var second = await new LayerBuilder().File("other", "o", 0x1A4, 65535).BuildAsync().ConfigureAwait(false);
        await OciLayerStoreTests.IngestAsync(test, first, second).ConfigureAwait(false);

        var image = await new OciLayerStore(test.Store)
            .UnpackAsync([first.Descriptor, second.Descriptor], new OciUnpackOptions { Policy = OciUnpackPolicy.FullOci }, test.Lease, TestContext.CancellationToken)
            .ConfigureAwait(false);

        var reader = await test.Store.Snapshots.OpenReaderAsync(image.SnapshotKey, TestContext.CancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            var secret = reader.Stat("data/secret")!;
            Assert.AreEqual((4321U, 4321U, 0x180U), (secret.UserId, secret.GroupId, secret.Mode & 0xFFFU));
            Assert.AreEqual(1000U, reader.Stat("plain")!.UserId);
            Assert.AreEqual(65535U, reader.Stat("other")!.UserId);
            Assert.AreEqual(0x1C0U, reader.Stat("data")!.Mode & 0xFFFU);
        }
    }

    [TestMethod(Requires = StorageTestLane.Mapped)]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-016 Rootless operation")]
    [DataRow(StorageBackendKind.Reflink)]
    [DataRow(StorageBackendKind.Overlay)]
    public async Task Mapped_nonzero_owner_content_survives_commit_read_export_and_removal(StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layer = await new LayerBuilder().File("secret", "before", 0x180, 4321).BuildAsync().ConfigureAwait(false);
        await OciLayerStoreTests.IngestAsync(test, layer).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var image = await layers.UnpackAsync(
            [layer.Descriptor], new OciUnpackOptions { Policy = OciUnpackPolicy.FullOci }, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        var key = SnapshotKey.Create("mapped/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("mapped/build"), image.SnapshotKey, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                var content = "after"u8.ToArray();
                await writer.WriteFileAsync("secret", new FileMetadata { Mode = 0x180, UserId = 4321, GroupId = 4321 },
                    new MemoryStream(content), content.Length, TestContext.CancellationToken).ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            var secret = reader.Stat("secret")!;
            Assert.AreEqual((4321U, 4321U, 0x180U), (secret.UserId, secret.GroupId, secret.Mode & 0xFFFU));
            Assert.AreSequenceEqual("after"u8.ToArray(), reader.ReadFile("secret", 5));
        }

        using var export = new MemoryStream();
        _ = await layers.ExportDiffAsync(key, export, new OciCommitOptions { Compression = OciCompression.Uncompressed }, TestContext.CancellationToken)
            .ConfigureAwait(false);
        export.Position = 0;
        using var tar = new TarReader(export);
        var entry = Assert.IsInstanceOfType<TarEntry>(await tar.GetNextEntryAsync(cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual("secret", entry.Name);
        Assert.AreEqual(4321, entry.Uid);
        Assert.AreEqual(4321, entry.Gid);
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, entry.Mode);
        using var contentReader = new StreamReader(Assert.IsInstanceOfType<Stream>(entry.DataStream));
        Assert.AreEqual("after", await contentReader.ReadToEndAsync(TestContext.CancellationToken).ConfigureAwait(false));

        await test.Lease.DisposeAsync().ConfigureAwait(false);
        await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsNull(await test.Store.Snapshots.StatAsync(key, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod(Requires = StorageTestLane.Mapped)]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-016 Rootless operation")]
    public async Task A_mapped_store_cannot_be_reopened_under_another_identity()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var options = TestStore.Options(Path.Combine(directory, "store"), StorageBackendKind.Reflink);
            await using (await StorageStore.OpenAsync(options, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false))
            {
            }

            var squash = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
                await StorageStore.OpenAsync(options with { Identity = StorageIdentity.Rootless }, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.AreEqual(StorageErrorCodes.StoreOpenFailed, squash.Code);
            await using (await StorageStore.OpenAsync(options, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false))
            {
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod(Requires = StorageTestLane.NonRoot)]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-016 Rootless operation")]
    public async Task Mapped_identity_is_rejected_outside_a_user_namespace_root()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var options = TestStore.Options(Path.Combine(directory, "store"), StorageBackendKind.Reflink) with { Identity = StorageIdentity.MappedRootless };

            var failure = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
                await StorageStore.OpenAsync(options, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.AreEqual(StorageErrorCodes.Unsupported, failure.Code);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
