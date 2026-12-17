namespace Mauve.Storage.Tests;

/// <summary>Backend contract tests that run without privileges (reflink with copy fallback and rootless overlay trees).</summary>
[TestClass]
public sealed class SnapshotStoreTests
{
    internal static SnapshotWriterOptions WriterOptions => new()
    {
        Ownership = StorageTestEnvironment.PreservesOwnership ? OwnershipMode.Preserve : OwnershipMode.Squash,
    };

    internal static FileMetadata Directory => new() { Mode = 0x1ED };

    internal static FileMetadata File => new() { Mode = 0x1A4, ModifiedTime = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000) };

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-003 Crash-consistent filesystem metadata and multi-process locking")]
    [DataRow((int)SnapshotStore.CommitPhase.BeforeMetadataWrite, StorageBackendKind.Reflink)]
    [DataRow((int)SnapshotStore.CommitPhase.BeforeActiveSync, StorageBackendKind.Reflink)]
    [DataRow((int)SnapshotStore.CommitPhase.BeforeCommittedSync, StorageBackendKind.Reflink)]
    [DataRow((int)SnapshotStore.CommitPhase.BeforeMetadataWrite, StorageBackendKind.Overlay)]
    [DataRow((int)SnapshotStore.CommitPhase.BeforeActiveSync, StorageBackendKind.Overlay)]
    [DataRow((int)SnapshotStore.CommitPhase.BeforeCommittedSync, StorageBackendKind.Overlay)]
    public async Task Failed_commit_directory_sync_does_not_leave_a_dangling_published_name(int failedSync, StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var activeKey = SnapshotKey.Create("active");
        var committedKey = SnapshotKey.Create("committed");
        var snapshot = await test.Store.Snapshots.PrepareAsync(activeKey, null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        test.Store.Snapshots.CommitTestHook = phase =>
        {
            if ((int)phase == failedSync)
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "injected directory sync failure");
            }
        };

        var failure = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await snapshot.CommitAsync(committedKey, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.IoFailed, failure.Code);
        _ = Assert.ThrowsExactly<InvalidOperationException>(() => snapshot.OpenWriter());
        test.Store.Snapshots.CommitTestHook = null;
        await snapshot.DisposeAsync().ConfigureAwait(false);

        Assert.IsNull(await test.Store.Snapshots.StatAsync(activeKey, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNull(await test.Store.Snapshots.StatAsync(committedKey, TestContext.CancellationToken).ConfigureAwait(false));
        var replacement = await test.Store.Snapshots.PrepareAsync(committedKey, null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await replacement.DisposeAsync().ConfigureAwait(false);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-003 Crash-consistent filesystem metadata and multi-process locking")]
    [DataRow((int)SnapshotStore.CommitPhase.BeforeRollbackRename, StorageBackendKind.Reflink)]
    [DataRow((int)SnapshotStore.CommitPhase.BeforeRollbackSync, StorageBackendKind.Reflink)]
    [DataRow((int)SnapshotStore.CommitPhase.BeforeRollbackRename, StorageBackendKind.Overlay)]
    [DataRow((int)SnapshotStore.CommitPhase.BeforeRollbackSync, StorageBackendKind.Overlay)]
    public async Task Unverifiable_commit_rollback_retains_the_snapshot(int failedRollback, StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var activeKey = SnapshotKey.Create("active");
        var committedKey = SnapshotKey.Create("committed");
        var snapshot = await test.Store.Snapshots.PrepareAsync(activeKey, null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        test.Store.Snapshots.CommitTestHook = phase =>
        {
            if (phase == SnapshotStore.CommitPhase.BeforeActiveSync || (int)phase == failedRollback)
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "injected directory sync failure");
            }
        };

        var failure = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await snapshot.CommitAsync(committedKey, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.IoFailed, failure.Code);
        var causes = Assert.IsExactInstanceOfType<AggregateException>(failure.InnerException);
        Assert.HasCount(2, causes.InnerExceptions);
        _ = Assert.ThrowsExactly<InvalidOperationException>(() => snapshot.OpenWriter());
        test.Store.Snapshots.CommitTestHook = null;
        await snapshot.DisposeAsync().ConfigureAwait(false);

        var retainedKey = failedRollback == (int)SnapshotStore.CommitPhase.BeforeRollbackRename ? committedKey : activeKey;
        var retained = await test.Store.Snapshots.StatAsync(retainedKey, TestContext.CancellationToken).ConfigureAwait(false);
        Assert.IsNotNull(retained);
        Assert.AreEqual(failedRollback == (int)SnapshotStore.CommitPhase.BeforeRollbackRename
            ? SnapshotKind.Committed : SnapshotKind.Active, retained.Kind);
        await test.Store.Snapshots.RemoveAsync(retainedKey, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-003 Crash-consistent filesystem metadata and multi-process locking")]
    public async Task Failed_commit_preserves_a_reopened_active_snapshot()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var activeKey = SnapshotKey.Create("active");
        var committedKey = SnapshotKey.Create("committed");
        var original = await test.Store.Snapshots.PrepareAsync(activeKey, null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        original.Release();
        await original.DisposeAsync().ConfigureAwait(false);
        var reopened = await test.Store.Snapshots.OpenActiveAsync(activeKey, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        test.Store.Snapshots.CommitTestHook = phase =>
        {
            if (phase == SnapshotStore.CommitPhase.BeforeActiveSync)
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "injected directory sync failure");
            }
        };

        _ = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await reopened.CommitAsync(committedKey, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        test.Store.Snapshots.CommitTestHook = null;
        await reopened.DisposeAsync().ConfigureAwait(false);

        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(activeKey, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNull(await test.Store.Snapshots.StatAsync(committedKey, TestContext.CancellationToken).ConfigureAwait(false));
        await test.Store.Snapshots.RemoveAsync(activeKey, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-003 Crash-consistent filesystem metadata and multi-process locking")]
    [DataRow("stat")]
    [DataRow("list")]
    [DataRow("diff")]
    [DataRow("active")]
    public async Task Snapshot_lookups_wait_until_commit_publication_is_durable(string operation)
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var activeKey = SnapshotKey.Create("active");
        var committedKey = SnapshotKey.Create("committed");
        var snapshot = await test.Store.Snapshots.PrepareAsync(activeKey, null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var snapshotScope = snapshot.ConfigureAwait(false);
        using var resumeCommit = new ManualResetEventSlim();
        var renamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Store.Snapshots.CommitTestHook = phase =>
        {
            if (phase == SnapshotStore.CommitPhase.BeforeActiveSync)
            {
                renamed.SetResult();
                if (!resumeCommit.Wait(TimeSpan.FromSeconds(10), TestContext.CancellationToken))
                {
                    throw new StorageException(StorageErrorCodes.IoFailed, "test commit rendezvous timed out");
                }
            }
        };
        var commit = Task.Run(async () => await snapshot.CommitAsync(committedKey, TestContext.CancellationToken).ConfigureAwait(false));
        try
        {
            await renamed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken).ConfigureAwait(false);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            _ = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            {
                switch (operation)
                {
                    case "stat":
                        _ = await test.Store.Snapshots.StatAsync(committedKey, cancellation.Token).ConfigureAwait(false);
                        break;
                    case "list":
                        await foreach (var _ in test.Store.Snapshots.ListAsync(cancellation.Token).ConfigureAwait(false))
                        {
                        }
                        break;
                    case "diff":
                        using (await test.Store.Snapshots.OpenDiffAsync(committedKey, cancellation.Token).ConfigureAwait(false))
                        {
                        }
                        break;
                    case "active":
                        await using (await test.Store.Snapshots.OpenActiveAsync(activeKey, test.Lease, cancellation.Token).ConfigureAwait(false))
                        {
                        }
                        break;
                    default:
                        throw new InvalidOperationException("Unknown test operation.");
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            resumeCommit.Set();
            _ = await commit.ConfigureAwait(false);
            test.Store.Snapshots.CommitTestHook = null;
        }

        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(committedKey, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-007 Overlay backend")]
    public void Test_store_cleanup_does_not_follow_directory_symlinks()
    {
        var fixture = TestStore.CreateDirectory();
        var root = Path.Combine(fixture, "root");
        var external = Path.Combine(fixture, "external", "nested");
        try
        {
            _ = System.IO.Directory.CreateDirectory(root);
            _ = System.IO.Directory.CreateDirectory(external);
            var mode = UnixFileMode.UserRead | UnixFileMode.UserExecute;
            System.IO.File.SetUnixFileMode(external, mode);
            _ = System.IO.Directory.CreateSymbolicLink(Path.Combine(root, "cycle"), root);
            _ = System.IO.Directory.CreateSymbolicLink(Path.Combine(root, "outside"), Path.GetDirectoryName(external)!);

            TestStore.RemoveTree(root);

            Assert.IsFalse(System.IO.Directory.Exists(root));
            Assert.AreEqual(mode, System.IO.File.GetUnixFileMode(external));
        }
        finally
        {
            if (System.IO.Directory.Exists(root))
            {
                System.IO.Directory.Delete(root, recursive: true);
            }

            TestStore.RemoveTree(fixture);
        }
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-014 References, leases, and garbage collection")]
    public async Task Protecting_a_committed_snapshot_waits_for_the_names_lock_and_cancellation_does_not_protect_it()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("protected");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("build"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var readerLease = await test.Store.AcquireLeaseAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerLeaseScope = readerLease.ConfigureAwait(false);
        using (test.Store.Snapshots.LockNames(CancellationToken.None))
        using (var cancellation = new CancellationTokenSource())
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            _ = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await test.Store.Snapshots.TryProtectAsync(key, readerLease, cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
        }

        Assert.IsTrue(await test.Store.Snapshots.TryProtectAsync(key, readerLease, TestContext.CancellationToken).ConfigureAwait(false));
        var inUse = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.InUse, inUse.Code);
        await readerLease.DisposeAsync().ConfigureAwait(false);
        await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
        var nextLease = await test.Store.AcquireLeaseAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await using var nextLeaseScope = nextLease.ConfigureAwait(false);
        Assert.IsFalse(await test.Store.Snapshots.TryProtectAsync(key, nextLease, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-005 Typed snapshot model")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Parent_resolution_waits_for_the_names_lock_before_creating_a_child(bool view)
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var missing = SnapshotKey.Create("missing");
        var child = SnapshotKey.Create("child");
        using (test.Store.Snapshots.LockNames(CancellationToken.None))
        using (var cancellation = new CancellationTokenSource())
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            _ = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            {
                if (view)
                {
                    _ = await test.Store.Snapshots.ViewAsync(child, missing, test.Lease, cancellation.Token).ConfigureAwait(false);
                }
                else
                {
                    _ = await test.Store.Snapshots.PrepareAsync(child, missing, null, test.Lease, cancellation.Token).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }

        Assert.IsNull(await test.Store.Snapshots.StatAsync(child, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsEmpty(Lease.ReadLive(test.Store.Layout, removeDead: false, onDead: null).Snapshots);
        var parent = SnapshotKey.Create("parent");
        var build = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("parent-build"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (build.ConfigureAwait(false))
        {
            _ = await build.CommitAsync(parent, TestContext.CancellationToken).ConfigureAwait(false);
        }

        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var childLease = await test.Store.AcquireLeaseAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await using var childLeaseScope = childLease.ConfigureAwait(false);
        var handle = view
            ? (IAsyncDisposable)await test.Store.Snapshots.ViewAsync(child, parent, childLease, TestContext.CancellationToken).ConfigureAwait(false)
            : await test.Store.Snapshots.PrepareAsync(child, parent, null, childLease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (handle.ConfigureAwait(false))
        {
            var inUse = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
                await test.Store.Snapshots.RemoveAsync(parent, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.AreEqual(StorageErrorCodes.InUse, inUse.Code);
        }

        await test.Store.Snapshots.RemoveAsync(parent, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-014 References, leases, and garbage collection")]
    public async Task Snapshot_reference_resolution_waits_for_the_names_lock_before_publication()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var name = ReferenceName.Create("test/reference");
        using (test.Store.Snapshots.LockNames(CancellationToken.None))
        using (var cancellation = new CancellationTokenSource())
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            _ = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await test.Store.References.SetAsync(
                    name, SnapshotKey.Create("missing"), cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
        }

        Assert.IsNull(await test.Store.References.GetAsync(name, TestContext.CancellationToken).ConfigureAwait(false));
        var parent = SnapshotKey.Create("parent");
        var build = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("parent-build"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (build.ConfigureAwait(false))
        {
            _ = await build.CommitAsync(parent, TestContext.CancellationToken).ConfigureAwait(false);
        }

        await test.Store.References.SetAsync(name, parent, TestContext.CancellationToken).ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var inUse = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(parent, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.InUse, inUse.Code);
        Assert.IsTrue(await test.Store.References.RemoveAsync(name, TestContext.CancellationToken).ConfigureAwait(false));
        await test.Store.Snapshots.RemoveAsync(parent, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-005 Typed snapshot model")]
    [DataRow(StorageBackendKind.Reflink)]
    [DataRow(StorageBackendKind.Overlay)]
    public async Task Committed_children_report_their_changes_relative_to_the_parent(StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        await AssertChildChangesAsync(test).ConfigureAwait(false);
    }

    /// <summary>The snapshot diff contract shared by every backend (the btrfs run is in the privileged lane).</summary>
    internal static async Task AssertChildChangesAsync(TestStore test)
    {
        var parent = SnapshotKey.Create("test/parent");
        var child = SnapshotKey.Create("test/child");

        var active = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("test/parent-build"), null, null, test.Lease).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(WriterOptions))
            {
                writer.CreateDirectory("etc", Directory);
                await WriteAsync(writer, "etc/keep", "keep").ConfigureAwait(false);
                await WriteAsync(writer, "etc/change", "before").ConfigureAwait(false);
                await WriteAsync(writer, "etc/remove", "gone").ConfigureAwait(false);
                writer.CreateDirectory("opaque", Directory);
                await WriteAsync(writer, "opaque/hidden", "hidden").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(parent).ConfigureAwait(false);
        }

        var childBuild = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("test/child-build"), parent, null, test.Lease).ConfigureAwait(false);
        await using (childBuild.ConfigureAwait(false))
        {
            using (var writer = childBuild.OpenWriter(WriterOptions))
            {
                await WriteAsync(writer, "etc/change", "after").ConfigureAwait(false);
                writer.Whiteout("etc/remove");
                writer.MarkOpaque("opaque");
                await WriteAsync(writer, "opaque/new", "new").ConfigureAwait(false);
                writer.CreateSymlink("link", "etc/keep", File);
                writer.Complete();
            }

            var info = await childBuild.CommitAsync(child).ConfigureAwait(false);
            Assert.AreEqual(SnapshotKind.Committed, info.Kind);
            Assert.AreEqual(parent, info.Parent);
        }

        using var diff = await test.Store.Snapshots.OpenDiffAsync(child).ConfigureAwait(false);
        var changes = diff.EnumerateChanges().ToList();
        Assert.Contains(change => change is { Kind: SnapshotChangeKind.Upsert, Path: "etc/change", Type: SnapshotEntryType.RegularFile }, changes);
        Assert.Contains(change => change is { Kind: SnapshotChangeKind.Delete, Path: "etc/remove" }, changes);
        Assert.Contains(change => change is { Kind: SnapshotChangeKind.Upsert, Path: "opaque/new" }, changes);
        Assert.Contains(change => change is { Kind: SnapshotChangeKind.Upsert, Path: "link", Type: SnapshotEntryType.Symlink, LinkTarget: "etc/keep" }, changes);
        Assert.DoesNotContain(change => change.Path == "etc/keep", changes);
        Assert.IsTrue(
            changes.Any(change => change is { Kind: SnapshotChangeKind.Opaque, Path: "opaque" }) ||
            changes.Any(change => change is { Kind: SnapshotChangeKind.Delete, Path: "opaque/hidden" }));
        var changed = changes.Single(change => change.Path == "etc/change");
        using var reader = new StreamReader(diff.OpenContent(changed));
        Assert.AreEqual("after", await reader.ReadToEndAsync().ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-009 Reflink backend")]
    public async Task Reflink_children_contain_the_full_parent_tree()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Reflink).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("base");
        var active = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("base-build"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(WriterOptions))
            {
                await WriteAsync(writer, "file", "content").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(parent, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var container = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("container"), parent, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var plan = container.GetMountPlan();

        Assert.AreEqual(MountPlanKind.Bind, plan.Kind);
        Assert.IsFalse(plan.ReadOnly);
        Assert.AreEqual("content", await System.IO.File.ReadAllTextAsync(Path.Combine(plan.Source, "file"), TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsTrue(test.Store.Backend.Supports(StorageCapabilities.CopyFallback) || test.Store.Backend.Supports(StorageCapabilities.Reflink));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-007 Overlay backend")]
    public async Task Overlay_plans_stack_lower_layers_with_the_newest_first()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        SnapshotKey? parent = null;
        for (var index = 0; index < 2; index++)
        {
            var key = SnapshotKey.Create("layer/" + index);
            var active = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("build/" + index), parent, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
            await using var activeScope = active.ConfigureAwait(false);
            using (var writer = active.OpenWriter(WriterOptions))
            {
                await WriteAsync(writer, "file" + index, "x").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
            parent = key;
        }

        var container = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("container"), parent, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var plan = container.GetMountPlan();
        // Linux 6.8+ appends one lowerdir+ per layer; older kernels take a single colon-joined lowerdir.
        var lowers = plan.Parameters.Where(parameter => parameter.Key == "lowerdir+").Select(parameter => parameter.Value!)
            .Concat(plan.Parameters.Where(parameter => parameter.Key == "lowerdir").SelectMany(parameter => parameter.Value!.Split(':')))
            .ToList();

        Assert.AreEqual(MountPlanKind.FileSystem, plan.Kind);
        Assert.AreEqual("overlay", plan.FileSystemType);
        Assert.HasCount(2, lowers);
        Assert.IsTrue(System.IO.File.Exists(Path.Combine(lowers[0], "file1")));
        Assert.IsTrue(System.IO.File.Exists(Path.Combine(lowers[1], "file0")));
        Check.All(lowers, lower => Assert.StartsWith(Path.Combine(test.Directory, "store", "snapshots"), lower, StringComparison.Ordinal));
        Assert.Contains(parameter => parameter.Key == "upperdir", plan.Parameters);
        Assert.Contains(parameter => parameter.Key == "workdir", plan.Parameters);
        Assert.AreEqual(!StorageTestEnvironment.UseRootStorageIdentity, plan.Parameters.Any(parameter => parameter.Key == "userxattr"));
        Assert.IsTrue(plan.NoSetUid);
        Assert.IsTrue(plan.NoDevices);

        var view = await test.Store.Snapshots.ViewAsync(SnapshotKey.Create("view"), parent!.Value, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        var viewPlan = view.GetMountPlan();
        Assert.IsTrue(viewPlan.ReadOnly);
        Assert.DoesNotContain(parameter => parameter.Key == "upperdir", viewPlan.Parameters);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-005 Typed snapshot model")]
    [DataRow(StorageBackendKind.Reflink)]
    [DataRow(StorageBackendKind.Overlay)]
    public async Task Disposing_an_uncommitted_snapshot_removes_it(StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("scratch");
        var active = await test.Store.Snapshots.PrepareAsync(key, null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            Assert.IsNotNull(await test.Store.Snapshots.StatAsync(key, TestContext.CancellationToken).ConfigureAwait(false));
        }

        Assert.IsNull(await test.Store.Snapshots.StatAsync(key, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-005 Typed snapshot model")]
    public async Task Duplicate_keys_and_missing_parents_fail_with_stable_codes()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("one");
        var active = await test.Store.Snapshots.PrepareAsync(key, null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var activeScope = active.ConfigureAwait(false);

        var duplicate = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.PrepareAsync(key, null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        var missing = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("two"), SnapshotKey.Create("absent"), null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        var activeParent = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("three"), key, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(StorageErrorCodes.AlreadyExists, duplicate.Code);
        Assert.AreEqual(StorageErrorCodes.NotFound, missing.Code);
        Assert.IsNotNull(activeParent.Code);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-014 References, leases, and garbage collection")]
    public async Task Parents_with_children_cannot_be_removed()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("parent");
        var active = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("parent-build"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            _ = await active.CommitAsync(parent, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("child"), parent, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var childScope = child.ConfigureAwait(false);

        var error = await Assert.ThrowsExactlyAsync<StorageException>(async () => await test.Store.Snapshots.RemoveAsync(parent, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(StorageErrorCodes.InUse, error.Code);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-014 References, leases, and garbage collection")]
    public async Task Eviction_removes_unreferenced_committed_snapshots_only_after_leases_end()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var kept = SnapshotKey.Create("kept");
        var dropped = SnapshotKey.Create("dropped");
        foreach (var key in new[] { kept, dropped })
        {
            var active = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create(key.Value + "-build"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
            await using var activeScope = active.ConfigureAwait(false);
            using (var writer = active.OpenWriter(WriterOptions))
            {
                await WriteAsync(writer, "content", key.Value).ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        await test.Store.References.SetAsync(ReferenceName.Create("test/kept"), kept, TestContext.CancellationToken).ConfigureAwait(false);
        var evictAll = new GcOptions { MinimumAge = TimeSpan.Zero, Eviction = new EvictionPolicy(0, 1) };
        var whileLeased = await test.Store.CollectGarbageAsync(evictAll, TestContext.CancellationToken).ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        var withoutTargets = await test.Store.CollectGarbageAsync(new GcOptions { MinimumAge = TimeSpan.Zero }, TestContext.CancellationToken).ConfigureAwait(false);
        var afterLease = await test.Store.CollectGarbageAsync(evictAll, TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(0, whileLeased.RemovedSnapshots);
        Assert.AreEqual(0, withoutTargets.RemovedSnapshots);
        Assert.AreEqual(1, afterLease.RemovedSnapshots);
        Assert.IsFalse(afterLease.TargetsMet);
        Assert.IsNotNull(await test.Store.Snapshots.StatAsync(kept, TestContext.CancellationToken).ConfigureAwait(false));
        Assert.IsNull(await test.Store.Snapshots.StatAsync(dropped, TestContext.CancellationToken).ConfigureAwait(false));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-003 Crash-consistent filesystem metadata and multi-process locking")]
    public async Task A_store_reopens_with_its_recorded_backend_and_content()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var first = await TestStore.CreateAsync(directory, StorageBackendKind.Overlay).ConfigureAwait(false);
            await using (first.ConfigureAwait(false))
            {
                var active = await first.Store.Snapshots.PrepareAsync(SnapshotKey.Create("build"), null, null, first.Lease, TestContext.CancellationToken).ConfigureAwait(false);
                await using var activeScope = active.ConfigureAwait(false);
                _ = await active.CommitAsync(SnapshotKey.Create("persisted"), TestContext.CancellationToken).ConfigureAwait(false);
                await first.Store.References.SetAsync(ReferenceName.Create("keep"), SnapshotKey.Create("persisted"), TestContext.CancellationToken).ConfigureAwait(false);
            }

            var reopened = await StorageStore.OpenAsync(TestStore.Options(Path.Combine(directory, "store"), StorageBackendKind.Auto), cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
            await using var reopenedScope = reopened.ConfigureAwait(false);
            Assert.AreEqual(StorageBackendKind.Overlay, reopened.Backend.Kind);
            Assert.IsNotNull(await reopened.Snapshots.StatAsync(SnapshotKey.Create("persisted"), TestContext.CancellationToken).ConfigureAwait(false));

            var mismatch = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
                await StorageStore.OpenAsync(TestStore.Options(Path.Combine(directory, "store"), StorageBackendKind.Reflink), cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.AreEqual(StorageErrorCodes.StoreOpenFailed, mismatch.Code);
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-004 Backend selection and capability probing")]
    public async Task Reflink_fails_closed_without_clone_support_unless_copy_fallback_is_allowed()
    {
        var directory = TestStore.CreateDirectory("/dev/shm");
        try
        {
            var options = TestStore.Options(Path.Combine(directory, "store"), StorageBackendKind.Reflink) with { AllowCopyFallback = false };

            var error = await Assert.ThrowsExactlyAsync<StorageException>(async () => await StorageStore.OpenAsync(options, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.AreEqual(StorageErrorCodes.Unsupported, error.Code);
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [TestMethod(Requires = StorageTestLane.NonRoot)]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-004 Backend selection and capability probing")]
    public async Task Root_identity_fails_closed_for_unprivileged_callers()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var options = TestStore.Options(Path.Combine(directory, "store"), StorageBackendKind.Reflink) with { Identity = StorageIdentity.Root };

            var error = await Assert.ThrowsExactlyAsync<StorageException>(async () => await StorageStore.OpenAsync(options, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.AreEqual(StorageErrorCodes.Unsupported, error.Code);
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-015 Per-container quotas")]
    public async Task Quota_requests_fail_closed_when_the_backend_cannot_enforce_them()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        Assert.IsFalse(test.Store.Backend.Supports(StorageCapabilities.Quota));

        var error = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("quota"), null, new PrepareOptions { QuotaBytes = 1 << 20 }, test.Lease, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        Assert.AreEqual(StorageErrorCodes.QuotaUnavailable, error.Code);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-007 Overlay backend")]
    public async Task Overlay_chains_are_bounded_by_the_kernel_lower_layer_limit()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);

        var (deepest, top) = await BuildMaximumChainAsync(test).ConfigureAwait(false);
        var error = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("too-deep"), top, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.ChainTooDeep, error.Code);

        var container = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("deepest"), deepest, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var plan = container.GetMountPlan();
        var appended = plan.Parameters.Where(parameter => parameter.Key == "lowerdir+").ToList();
        var legacy = plan.Parameters.Where(parameter => parameter.Key == "lowerdir").ToList();
        Assert.AreEqual(test.Store.Backend.MaximumChainDepth - 1, appended.Count + legacy.Sum(parameter => parameter.Value!.Split(':').Length));
        Check.All(appended.Concat(legacy), parameter =>
        {
            var length = System.Text.Encoding.UTF8.GetByteCount(parameter.Value!);
            Assert.IsGreaterThanOrEqualTo(1, length);
            Assert.IsLessThanOrEqualTo(255, length);
        });
    }

    /// <summary>
    /// Commits the longest chain the backend accepts (<see cref="StorageBackendInfo.MaximumChainDepth"/> snapshots)
    /// and returns the deepest snapshot a container may still use as its parent and the chain top.
    /// </summary>
    internal static async Task<(SnapshotKey Deepest, SnapshotKey Top)> BuildMaximumChainAsync(TestStore test)
    {
        var maximum = test.Store.Backend.MaximumChainDepth;
        Assert.IsGreaterThanOrEqualTo(2, maximum);
        Assert.IsLessThanOrEqualTo(501, maximum);
        SnapshotKey? parent = null;
        for (var depth = 0; depth < maximum; depth++)
        {
            var key = SnapshotKey.Create("chain/" + depth);
            var active = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("chain-build/" + depth), parent, null, test.Lease).ConfigureAwait(false);
            await using (active.ConfigureAwait(false))
            {
                if (depth is 0 || depth == maximum - 2)
                {
                    using var writer = active.OpenWriter(WriterOptions);
                    await WriteAsync(writer, "layer" + depth, depth.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
                    writer.Complete();
                }

                _ = await active.CommitAsync(key).ConfigureAwait(false);
            }

            parent = key;
        }

        return (SnapshotKey.Create("chain/" + (maximum - 2)), parent!.Value);
    }

    internal static async Task WriteAsync(SnapshotWriter writer, string path, string content)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        await writer.WriteFileAsync(path, File, new MemoryStream(bytes), bytes.Length).ConfigureAwait(false);
    }

    public TestContext TestContext { get; set; } = null!;
}
