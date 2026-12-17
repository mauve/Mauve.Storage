using System.Security.Cryptography;

namespace Mauve.Storage.Tests;

[TestClass]
public sealed class BlobStoreTests
{
    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-002 Verified content-addressed blob store")]
    public async Task Ingest_verifies_and_publishes_content()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var content = RandomNumberGenerator.GetBytes(300_000);
        var digest = Digest.Compute(content);

        var info = await test.Store.Blobs.IngestAsync(digest, content.Length, new MemoryStream(content), test.Lease, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(new BlobInfo(digest, content.Length), info);
        Assert.AreEqual(info, await test.Store.Blobs.TryGetAsync(digest, verify: true, TestContext.CancellationToken).ConfigureAwait(false));
        var read = await test.Store.Blobs.OpenReadAsync(digest, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readScope = read.ConfigureAwait(false);
        var copy = new MemoryStream();
        await read.CopyToAsync(copy, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreSequenceEqual(content, copy.ToArray());
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-002 Verified content-addressed blob store")]
    public async Task Ingest_rejects_a_digest_mismatch_without_publishing()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var digest = Digest.Compute("expected"u8);

        var error = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Blobs.IngestAsync(digest, 6, new MemoryStream("actual"u8.ToArray()), test.Lease, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(StorageErrorCodes.DigestMismatch, error.Code);
        Assert.IsNull(await test.Store.Blobs.TryGetAsync(digest, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsEmpty(Directory.EnumerateFiles(Path.Combine(test.Directory, "store", "ingest")));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-002 Verified content-addressed blob store")]
    public async Task Ingest_rejects_content_longer_than_declared()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var content = "0123456789"u8.ToArray();

        var error = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Blobs.IngestAsync(Digest.Compute(content), 5, new MemoryStream(content), test.Lease, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreNotEqual(0, error.Code.Length);
        Assert.IsNull(await test.Store.Blobs.TryGetAsync(Digest.Compute(content), cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-002 Verified content-addressed blob store")]
    public async Task Writer_computes_the_digest_of_unknown_content()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        BlobInfo info;
        var writer = await test.Store.Blobs.CreateWriterAsync(cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteAsync("commit output"u8.ToArray(), TestContext.CancellationToken).ConfigureAwait(false);
            info = await writer.CommitAsync(test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        }

        Assert.AreEqual(Digest.Compute("commit output"u8), info.Digest);
        Assert.Contains(info, await ToListAsync(test.Store.Blobs.ListAsync(TestContext.CancellationToken)).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-002 Verified content-addressed blob store")]
    public async Task Verification_detects_a_corrupted_blob()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var content = "intact"u8.ToArray();
        var digest = Digest.Compute(content);
        _ = await test.Store.Blobs.IngestAsync(digest, content.Length, new MemoryStream(content), test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        var path = Path.Combine(test.Directory, "store", "blobs", "sha256", digest.Hex);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await File.WriteAllBytesAsync(path, "broken"u8.ToArray(), TestContext.CancellationToken).ConfigureAwait(false);

        var error = await Assert.ThrowsExactlyAsync<StorageException>(async () => await test.Store.Blobs.TryGetAsync(digest, verify: true, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(StorageErrorCodes.DigestMismatch, error.Code);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-014 References, leases, and garbage collection")]
    public async Task Eviction_keeps_leased_and_referenced_blobs_and_removes_the_rest()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var referenced = await IngestAsync(test, "referenced"u8.ToArray(), test.Lease).ConfigureAwait(false);
        var leased = await IngestAsync(test, "leased"u8.ToArray(), test.Lease).ConfigureAwait(false);
        await test.Store.References.SetAsync(ReferenceName.Create("test/keep"), referenced, TestContext.CancellationToken).ConfigureAwait(false);
        Digest orphan;
        var temporary = await test.Store.AcquireLeaseAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await using (temporary.ConfigureAwait(false))
        {
            orphan = await IngestAsync(test, "orphan"u8.ToArray(), temporary).ConfigureAwait(false);
        }

        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var second = await test.Store.AcquireLeaseAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await using var secondScope = second.ConfigureAwait(false);
        _ = await test.Store.Blobs.TryProtectAsync(leased, second, TestContext.CancellationToken).ConfigureAwait(false);

        var withoutTargets = await test.Store.CollectGarbageAsync(new GcOptions { MinimumAge = TimeSpan.Zero }, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(0, withoutTargets.RemovedBlobs);
        var result = await test.Store.CollectGarbageAsync(new GcOptions { MinimumAge = TimeSpan.Zero, Eviction = new EvictionPolicy(0, 1) }, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(1, result.RemovedBlobs);
        Assert.IsNotNull(await test.Store.Blobs.TryGetAsync(referenced, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNotNull(await test.Store.Blobs.TryGetAsync(leased, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNull(await test.Store.Blobs.TryGetAsync(orphan, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-002 Verified content-addressed blob store")]
    public async Task Concurrent_ingests_of_one_digest_from_separate_store_instances_publish_one_blob()
    {
        var first = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var firstScope = first.ConfigureAwait(false);
        // A second open of the same root has its own lock file descriptions, exactly like another process.
        var second = await TestStore.CreateAsync(first.Directory, StorageBackendKind.Reflink).ConfigureAwait(false);
        await using var secondScope = second.ConfigureAwait(false);
        var content = RandomNumberGenerator.GetBytes(1 << 20);
        var digest = Digest.Compute(content);
        const int Writers = 4;
        var rendezvous = new Rendezvous(Writers);

        // Every writer pauses half-way until all have started, so all race past the existence check and publish.
        var results = await Task.WhenAll(Enumerable.Range(0, Writers).Select(index => Task.Run(async () =>
        {
            var owner = index % 2 == 0 ? first : second;
            return await owner.Store.Blobs.IngestAsync(digest, content.Length, new RendezvousStream(content, content.Length / 2, rendezvous), owner.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        }))).ConfigureAwait(false);

        Check.All(results, result => Assert.AreEqual(new BlobInfo(digest, content.Length), result));
        Assert.AreSequenceEqual([digest.Hex], Directory.EnumerateFileSystemEntries(Path.Combine(first.Directory, "store", "blobs", "sha256")).Select(Path.GetFileName));
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(Path.Combine(first.Directory, "store", "ingest")));
        Assert.AreEqual(new BlobInfo(digest, content.Length), await second.Store.Blobs.TryGetAsync(digest, verify: true, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-002 Verified content-addressed blob store")]
    public async Task A_cancelled_ingest_leaves_no_temporary_file_and_publishes_nothing()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var content = RandomNumberGenerator.GetBytes(1 << 20);
        var digest = Digest.Compute(content);
        using var cancellation = new CancellationTokenSource();
        var rendezvous = new Rendezvous(1, cancellation.Cancel);

        _ = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await test.Store.Blobs.IngestAsync(digest, content.Length, new RendezvousStream(content, content.Length / 2, rendezvous), test.Lease, cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.IsNull(await test.Store.Blobs.TryGetAsync(digest, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(Path.Combine(test.Directory, "store", "ingest")));
    }

    private static async Task<Digest> IngestAsync(TestStore test, byte[] content, Lease lease)
    {
        var digest = Digest.Compute(content);
        _ = await test.Store.Blobs.IngestAsync(digest, content.Length, new MemoryStream(content), lease).ConfigureAwait(false);
        return digest;
    }

    internal static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source.ConfigureAwait(false))
        {
            list.Add(item);
        }

        return list;
    }

    public TestContext TestContext { get; set; } = null!;
}
