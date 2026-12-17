using System.Diagnostics;
using System.Security.Cryptography;

namespace Mauve.Storage.Tests;

/// <summary>LRU eviction order, eviction targets, and lease liveness across processes.</summary>
[TestClass]
public sealed class GarbageCollectionTests
{
    private static readonly GcOptions EvictEverything = new() { MinimumAge = TimeSpan.Zero, Eviction = new EvictionPolicy(0, 1) };

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-030 Single-victim snapshot-only LRU eviction")]
    public async Task Snapshot_only_eviction_respects_lru_parents_references_leases_and_blobs()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var blob = await IngestAsync(test, test.Lease).ConfigureAwait(false);
        var oldest = await CommitAsync(test, "eviction/oldest").ConfigureAwait(false);
        var newest = await CommitAsync(test, "eviction/newest").ConfigureAwait(false);
        var parent = await CommitAsync(test, "eviction/parent").ConfigureAwait(false);
        var child = await CommitAsync(test, "eviction/child", parent).ConfigureAwait(false);
        var leased = await CommitAsync(test, "eviction/leased").ConfigureAwait(false);
        var reference = ReferenceName.Create("eviction/protected");
        await test.Store.References.SetAsync(reference, child, TestContext.CancellationToken).ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var reader = await test.Store.Snapshots.OpenReaderAsync(leased, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        var now = DateTime.UtcNow;
        SetSnapshotUsed(test, parent, now.AddHours(-6));
        SetSnapshotUsed(test, child, now.AddHours(-5));
        SetSnapshotUsed(test, leased, now.AddHours(-4));
        SetSnapshotUsed(test, oldest, now.AddHours(-3));
        SetSnapshotUsed(test, newest, now.AddHours(-2));
        SetBlobUsed(test, blob, now.AddHours(-7));

        Assert.AreEqual(oldest, await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual(newest, await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNull(await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNotNull(await test.Store.Blobs.TryGetAsync(blob, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(parent, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(child, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(leased, TestContext.CancellationToken).ConfigureAwait(false));

        await reader.DisposeAsync().ConfigureAwait(false);
        Assert.IsTrue(await test.Store.References.RemoveAsync(reference, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual(child, await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual(parent, await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual(leased, await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNull(await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-030 Single-victim snapshot-only LRU eviction")]
    public async Task Snapshot_only_eviction_fails_without_deleting_when_last_use_metadata_is_missing()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var missing = await CommitAsync(test, "eviction/missing").ConfigureAwait(false);
        var other = await CommitAsync(test, "eviction/other").ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var link = new FileInfo(Path.Combine(test.Directory, "store", "names", "committed", missing.Encode())).LinkTarget
            ?? throw new InvalidOperationException("committed name is not a link");
        File.Delete(Path.Combine(test.Directory, "store", "snapshots", Path.GetFileName(link), SnapshotStore.UsedName));

        var error = await Assert.ThrowsExactlyAsync<StorageException>(
            async () => await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(StorageErrorCodes.IoFailed, error.Code);
        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(missing, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(other, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-030 Single-victim snapshot-only LRU eviction")]
    public async Task Snapshot_only_eviction_rejects_malformed_reference_and_cancellation_without_deleting()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = await CommitAsync(test, "eviction/keep").ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var reference = Path.Combine(test.Directory, "store", "refs", ReferenceName.Create("bad").Encode());
        _ = File.CreateSymbolicLink(reference, "invalid-target");

        var error = await Assert.ThrowsExactlyAsync<StorageException>(
            async () => await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.IoFailed, error.Code);
        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(key, TestContext.CancellationToken).ConfigureAwait(false));

        File.Delete(reference);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(false);
        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await test.Store.EvictOldestSnapshotAsync(cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(key, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-030 Single-victim snapshot-only LRU eviction")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Snapshot_only_eviction_rejects_malformed_parent_metadata_without_deleting(bool cycle)
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = await CommitAsync(test, "eviction/parent-metadata").ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var link = new FileInfo(Path.Combine(test.Directory, "store", "names", "committed", key.Encode())).LinkTarget
            ?? throw new InvalidOperationException("committed name is not a link");
        var parentPath = Path.Combine(test.Directory, "store", "snapshots", Path.GetFileName(link), SnapshotStore.ParentName);
        if (cycle)
        {
            _ = File.CreateSymbolicLink(parentPath, "../" + Path.GetFileName(link));
        }
        else
        {
            await File.WriteAllTextAsync(parentPath, "invalid", TestContext.CancellationToken).ConfigureAwait(false);
        }

        var error = await Assert.ThrowsExactlyAsync<StorageException>(
            async () => await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(StorageErrorCodes.IoFailed, error.Code);
        Assert.IsNotNull(new FileInfo(Path.Combine(test.Directory, "store", "names", "committed", key.Encode())).LinkTarget);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-030 Single-victim snapshot-only LRU eviction")]
    public async Task Snapshot_only_eviction_breaks_equal_last_use_ties_by_key()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var later = await CommitAsync(test, "eviction/z").ConfigureAwait(false);
        var earlier = await CommitAsync(test, "eviction/a").ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var sameTime = DateTime.UtcNow.AddHours(-1);
        SetSnapshotUsed(test, later, sameTime);
        SetSnapshotUsed(test, earlier, sameTime);

        Assert.AreEqual(earlier, await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false));
        Assert.AreEqual(later, await test.Store.EvictOldestSnapshotAsync(TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-030 Single-victim snapshot-only LRU eviction")]
    public async Task Snapshot_only_eviction_bounds_inventory_before_deletion()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = await CommitAsync(test, "eviction/bounded").ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);

        using (test.Store.EnterExclusive(CancellationToken.None))
        {
            var failure = Assert.ThrowsExactly<StorageException>(() => new SnapshotEviction(test.Store, 1).Evict(CancellationToken.None));
            Assert.AreEqual(StorageErrorCodes.LimitExceeded, failure.Code);
        }

        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(key, TestContext.CancellationToken).ConfigureAwait(false));
        using (test.Store.EnterExclusive(CancellationToken.None))
        {
            Assert.AreEqual(key, new SnapshotEviction(test.Store, 2).Evict(CancellationToken.None));
        }
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-030 Single-victim snapshot-only LRU eviction")]
    public async Task Snapshot_only_eviction_includes_live_lease_entries_in_its_bound()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var candidate = await CommitAsync(test, "eviction/candidate").ConfigureAwait(false);
        var protectedKey = await CommitAsync(test, "eviction/protected").ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var reader = await test.Store.Snapshots.OpenReaderAsync(protectedKey, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);

        using (test.Store.EnterExclusive(CancellationToken.None))
        {
            var failure = Assert.ThrowsExactly<StorageException>(() => new SnapshotEviction(test.Store, 6).Evict(CancellationToken.None));
            Assert.AreEqual(StorageErrorCodes.LimitExceeded, failure.Code);
        }

        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(candidate, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(protectedKey, TestContext.CancellationToken).ConfigureAwait(false));
        using (test.Store.EnterExclusive(CancellationToken.None))
        {
            Assert.AreEqual(candidate, new SnapshotEviction(test.Store, 7).Evict(CancellationToken.None));
        }

        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(protectedKey, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-014 References, leases, and garbage collection")]
    public async Task Eviction_removes_blobs_and_snapshots_in_least_recently_used_order_until_the_target_is_met()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var blobA = await IngestAsync(test, test.Lease).ConfigureAwait(false);
        var blobB = await IngestAsync(test, test.Lease).ConfigureAwait(false);
        var snapshotS = await CommitAsync(test, "lru/s").ConfigureAwait(false);
        var snapshotT = await CommitAsync(test, "lru/t").ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var now = DateTime.UtcNow;
        SetSnapshotUsed(test, snapshotS, now.AddHours(-5));
        SetBlobUsed(test, blobA, now.AddHours(-4));
        SetBlobUsed(test, blobB, now.AddHours(-2));
        SetSnapshotUsed(test, snapshotT, now.AddHours(-1));
        Assert.IsLessThanOrEqualTo(TimeSpan.FromSeconds(1), (now.AddHours(-5) - (await test.Store.Snapshots.StatAsync(snapshotS, TestContext.CancellationToken).ConfigureAwait(false))!.LastUsed.UtcDateTime).Duration());

        // Using S through a view records the access, moving it from the oldest to the newest entry.
        var lease = await test.Store.AcquireLeaseAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var view = await test.Store.Snapshots.ViewAsync(SnapshotKey.Create("lru/view"), snapshotS, lease, TestContext.CancellationToken).ConfigureAwait(false);
            await view.DisposeAsync().ConfigureAwait(false);
        }

        var expected = new object[] { blobA, blobB, snapshotT, snapshotS };
        for (var index = 0; index < expected.Length; index++)
        {
            var usage = await test.Store.GetUsageAsync(TestContext.CancellationToken).ConfigureAwait(false);
            var target = new GcOptions { MinimumAge = TimeSpan.Zero, Eviction = new EvictionPolicy(0, usage.BlobBytes + usage.SnapshotBytes - 1) };

            var result = await test.Store.CollectGarbageAsync(target, TestContext.CancellationToken).ConfigureAwait(false);

            Assert.IsTrue(result.TargetsMet);
            Assert.AreEqual(1, result.RemovedBlobs + result.RemovedSnapshots);
            Assert.IsGreaterThan(0, result.ReclaimedBytes);
            for (var later = 0; later < expected.Length; later++)
            {
                Assert.AreEqual(later > index, await ExistsAsync(test, expected[later]).ConfigureAwait(false));
            }
        }
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-014 References, leases, and garbage collection")]
    public async Task Free_space_and_size_targets_stop_eviction_when_met_and_report_when_unreachable()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var blobs = new[]
        {
            await IngestAsync(test, test.Lease).ConfigureAwait(false),
            await IngestAsync(test, test.Lease).ConfigureAwait(false),
            await IngestAsync(test, test.Lease).ConfigureAwait(false),
        };
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var usage = await test.Store.GetUsageAsync(TestContext.CancellationToken).ConfigureAwait(false);

        var freeMet = await test.Store.CollectGarbageAsync(new GcOptions { MinimumAge = TimeSpan.Zero, Eviction = new EvictionPolicy(1, 0) }, TestContext.CancellationToken).ConfigureAwait(false);
        var sizeMet = await test.Store.CollectGarbageAsync(new GcOptions { MinimumAge = TimeSpan.Zero, Eviction = new EvictionPolicy(0, usage.BlobBytes) }, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual((0, true), (freeMet.RemovedBlobs, freeMet.TargetsMet));
        Assert.AreEqual((0, true), (sizeMet.RemovedBlobs, sizeMet.TargetsMet));

        var unreachable = await test.Store.CollectGarbageAsync(new GcOptions
        {
            MinimumAge = TimeSpan.Zero,
            Eviction = new EvictionPolicy(usage.TotalBytes + (1L << 40), 0),
        }, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(3, unreachable.RemovedBlobs);
        Assert.IsFalse(unreachable.TargetsMet);
        Assert.AreEqual(usage.BlobBytes, unreachable.ReclaimedBytes);
        foreach (var blob in blobs)
        {
            Assert.IsNull(await test.Store.Blobs.TryGetAsync(blob, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
        }
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-014 References, leases, and garbage collection")]
    public async Task The_store_eviction_policy_applies_when_a_collection_does_not_override_it()
    {
        var test = await TestStore.CreateAsync(configure: static options => options with { Eviction = new EvictionPolicy(0, 1) }).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var blob = await IngestAsync(test, test.Lease).ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);

        var result = await test.Store.CollectGarbageAsync(new GcOptions { MinimumAge = TimeSpan.Zero }, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(1, result.RemovedBlobs);
        Assert.IsNull(await test.Store.Blobs.TryGetAsync(blob, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-014 References, leases, and garbage collection")]
    public async Task Leases_held_by_other_processes_protect_content_until_released_or_the_holder_dies()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var other = await TestStore.CreateAsync(test.Directory, StorageBackendKind.Reflink).ConfigureAwait(false);
        await using var otherScope = other.ConfigureAwait(false);
        var viaOtherInstance = await IngestAsync(other, other.Lease).ConfigureAwait(false);
        var viaOtherProcess = await IngestAsync(test, test.Lease).ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);

        // A lease as another process leaves it on disk: a flock-held lock file and one entry per protected item.
        var leaseDirectory = Path.Combine(test.Directory, "store", "leases", "other-process");
        _ = Directory.CreateDirectory(leaseDirectory);
        var lockPath = Path.Combine(leaseDirectory, "lock");
        await File.WriteAllBytesAsync(lockPath, [], TestContext.CancellationToken).ConfigureAwait(false);
        await File.WriteAllBytesAsync(Path.Combine(leaseDirectory, "blob:" + viaOtherProcess), [], TestContext.CancellationToken).ConfigureAwait(false);
        var start = new ProcessStartInfo("flock") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in new[] { "--exclusive", "--no-fork", lockPath, "sh", "-c", "echo held && exec sleep 600" })
        {
            start.ArgumentList.Add(argument);
        }

        using (var holder = Process.Start(start) ?? throw new InvalidOperationException("flock did not start"))
        {
            try
            {
                Assert.AreEqual("held", await holder.StandardOutput.ReadLineAsync(TestContext.CancellationToken).ConfigureAwait(false));

                var whileHeld = await test.Store.CollectGarbageAsync(EvictEverything, TestContext.CancellationToken).ConfigureAwait(false);

                Assert.AreEqual(0, whileHeld.RemovedBlobs);
                Assert.IsNotNull(await test.Store.Blobs.TryGetAsync(viaOtherInstance, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
                Assert.IsNotNull(await test.Store.Blobs.TryGetAsync(viaOtherProcess, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
            }
            finally
            {
                holder.Kill(entireProcessTree: true);
                await holder.WaitForExitAsync(TestContext.CancellationToken).ConfigureAwait(false);
            }
        }

        var afterCrash = await test.Store.CollectGarbageAsync(EvictEverything, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(1, afterCrash.RemovedBlobs);
        Assert.IsNull(await test.Store.Blobs.TryGetAsync(viaOtherProcess, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsFalse(Directory.Exists(leaseDirectory));
        Assert.IsNotNull(await test.Store.Blobs.TryGetAsync(viaOtherInstance, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));

        await other.Lease.DisposeAsync().ConfigureAwait(false);
        var afterRelease = await test.Store.CollectGarbageAsync(EvictEverything, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.AreEqual(1, afterRelease.RemovedBlobs);
        Assert.IsNull(await test.Store.Blobs.TryGetAsync(viaOtherInstance, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false));
    }

    private static async Task<Digest> IngestAsync(TestStore test, Lease lease)
    {
        var content = RandomNumberGenerator.GetBytes(16 * 1024);
        var digest = Digest.Compute(content);
        _ = await test.Store.Blobs.IngestAsync(digest, content.Length, new MemoryStream(content), lease).ConfigureAwait(false);
        return digest;
    }

    private static async Task<SnapshotKey> CommitAsync(TestStore test, string name, SnapshotKey? parent = null)
    {
        var key = SnapshotKey.Create(name);
        var active = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create(name + "-build"), parent, null, test.Lease).ConfigureAwait(false);
        await using var activeScope = active.ConfigureAwait(false);
        using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
        {
            await SnapshotStoreTests.WriteAsync(writer, "content", Convert.ToHexString(RandomNumberGenerator.GetBytes(8 * 1024))).ConfigureAwait(false);
            writer.Complete();
        }

        _ = await active.CommitAsync(key).ConfigureAwait(false);
        return key;
    }

    private static void SetBlobUsed(TestStore test, Digest digest, DateTime used) =>
        File.SetLastWriteTimeUtc(Path.Combine(test.Directory, "store", "blobs", "sha256", digest.Hex), used);

    private static void SetSnapshotUsed(TestStore test, SnapshotKey key, DateTime used)
    {
        var link = new FileInfo(Path.Combine(test.Directory, "store", "names", "committed", key.Encode())).LinkTarget
            ?? throw new InvalidOperationException("committed name is not a link");
        File.SetLastWriteTimeUtc(Path.Combine(test.Directory, "store", "snapshots", Path.GetFileName(link), SnapshotStore.UsedName), used);
    }

    private static async Task<bool> ExistsAsync(TestStore test, object item) => item switch
    {
        Digest digest => await test.Store.Blobs.TryGetAsync(digest).ConfigureAwait(false) is not null,
        SnapshotKey key => await test.Store.Snapshots.StatAsync(key).ConfigureAwait(false) is not null,
        _ => throw new ArgumentOutOfRangeException(nameof(item)),
    };

    public TestContext TestContext { get; set; } = null!;
}
