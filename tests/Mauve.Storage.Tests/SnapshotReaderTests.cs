namespace Mauve.Storage.Tests;

[TestClass]
public sealed class SnapshotReaderTests
{
    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-032 Committed reader root identity checks")]
    public async Task Pinned_identity_rejects_an_unavailable_inode()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Reflink).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var identity = Trees.Fs.Fstat(test.Store.Layout.Root);
        var incomplete = identity with { Mask = identity.Mask & ~Interop.LibC.StatxInode };

        Assert.IsTrue(identity.SameFile(identity));
        Assert.IsFalse(identity.SameFile(incomplete));
        Assert.IsFalse(incomplete.SameFile(identity));
        var subvolumeIdentity = identity with { Inode = 256 };
        Assert.IsFalse(Btrfs.BtrfsStorageBackend.SameSubvolumeRoot(
            subvolumeIdentity, 1, subvolumeIdentity with { Mask = incomplete.Mask }, 1));
        Assert.IsFalse(Btrfs.BtrfsStorageBackend.SameSubvolumeRoot(
            subvolumeIdentity, 1,
            subvolumeIdentity with { FileSystemMinor = subvolumeIdentity.FileSystemMinor ^ 1 }, 1));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-033 Path-opened store root identity checks")]
    public async Task Pinned_reader_rejects_replaced_store_root_path_and_recovers_after_restoration()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Reflink).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("root-pin/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("root-pin/active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "file", "content").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        var root = test.Store.RootPath;
        var moved = root + "-original";
        Directory.Move(root, moved);
        try
        {
            _ = Directory.CreateDirectory(root);
            Assert.AreEqual(StorageErrorCodes.LayerRejected,
                Assert.ThrowsExactly<StorageException>(() => reader.VerifyPinnedRoots(TestContext.CancellationToken)).Code);
            Assert.AreSequenceEqual("content"u8.ToArray(), reader.ReadFile("file", 7));
        }
        finally
        {
            Directory.Delete(root);
            Directory.Move(moved, root);
        }

        reader.VerifyPinnedRoots(TestContext.CancellationToken);
        Directory.Move(root, moved);
        try
        {
            _ = Directory.CreateSymbolicLink(root, moved);
            Assert.AreEqual(StorageErrorCodes.LayerRejected,
                Assert.ThrowsExactly<StorageException>(() => reader.VerifyPinnedRoots(TestContext.CancellationToken)).Code);
            Assert.AreSequenceEqual("content"u8.ToArray(), reader.ReadFile("file", 7));
        }
        finally
        {
            File.Delete(root);
            Directory.Move(moved, root);
        }

        reader.VerifyPinnedRoots(TestContext.CancellationToken);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-032 Committed reader root identity checks")]
    [DataRow(StorageBackendKind.Reflink)]
    [DataRow(StorageBackendKind.Overlay)]
    public async Task Pinned_reader_rejects_replaced_snapshot_roots_and_committed_name(StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("pin-check/parent");
        var child = SnapshotKey.Create("pin-check/child");
        var parentId = await CommitAsync("pin-check/parent-active", parent, null).ConfigureAwait(false);
        var childId = await CommitAsync("pin-check/child-active", child, parent).ConfigureAwait(false);
        var reader = await test.Store.Snapshots.OpenReaderAsync(child, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        var view = await test.Store.Snapshots.ViewAsync(
            SnapshotKey.Create("pin-check/view"), child, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        using var mount = view.OpenPinnedMountPlan();
        var otherView = await test.Store.Snapshots.ViewAsync(
            SnapshotKey.Create("pin-check/other-view"), parent, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var otherViewScope = otherView.ConfigureAwait(false);
        using var otherMount = otherView.OpenPinnedMountPlan();
        reader.VerifyPinnedRoots(TestContext.CancellationToken);
        reader.VerifyPinnedRoots(mount, TestContext.CancellationToken);
        Assert.AreEqual(StorageErrorCodes.LayerRejected,
            Assert.ThrowsExactly<StorageException>(() => reader.VerifyPinnedRoots(otherMount, TestContext.CancellationToken)).Code);

        foreach (var id in backend == StorageBackendKind.Overlay ? (string[])[childId, parentId] : [childId])
        {
            VerifyReplacement(Path.Combine(test.Directory, "store", "snapshots", id, StorageBackend.DataName));
        }

        foreach (var path in (string[])["snapshots", "names", "names/committed"])
        {
            VerifyReplacement(Path.Combine(test.Directory, "store", path));
        }

        if (backend == StorageBackendKind.Overlay)
        {
            using var childDirectory = Trees.Fs.OpenDirectory(test.Store.Layout.Snapshots, childId);
            Trees.Fs.Rename(childDirectory, SnapshotStore.ParentName, childDirectory, "parent-original", 0);
            try
            {
                Assert.AreEqual(StorageErrorCodes.LayerRejected,
                    Assert.ThrowsExactly<StorageException>(() => reader.VerifyPinnedRoots(TestContext.CancellationToken)).Code);
            }
            finally
            {
                Trees.Fs.Rename(childDirectory, "parent-original", childDirectory, SnapshotStore.ParentName, 0);
            }
        }

        var names = test.Store.Layout.Committed;
        var name = child.Encode();
        var savedName = name + "-original";
        Trees.Fs.Rename(names, name, names, savedName, 0);
        try
        {
            Trees.Fs.Symlink("../../snapshots/" + parentId, names, name);
            Assert.AreEqual(StorageErrorCodes.LayerRejected,
                Assert.ThrowsExactly<StorageException>(() => reader.VerifyPinnedRoots(TestContext.CancellationToken)).Code);
        }
        finally
        {
            _ = Trees.Fs.TryUnlink(names, name);
            Trees.Fs.Rename(names, savedName, names, name, 0);
        }

        reader.VerifyPinnedRoots(TestContext.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<OperationCanceledException>(() => reader.VerifyPinnedRoots(cancellation.Token));
        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => reader.VerifyPinnedRoots(TestContext.CancellationToken));
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => reader.VerifyPinnedRoots(mount, TestContext.CancellationToken));

        void VerifyReplacement(string directory)
        {
            var original = directory + "-original";
            Directory.Move(directory, original);
            try
            {
                _ = Directory.CreateDirectory(directory);
                try
                {
                    Assert.AreEqual(StorageErrorCodes.LayerRejected,
                        Assert.ThrowsExactly<StorageException>(() => reader.VerifyPinnedRoots(TestContext.CancellationToken)).Code);
                }
                finally
                {
                    Directory.Delete(directory);
                }

                _ = Directory.CreateSymbolicLink(directory, original);
                try
                {
                    Assert.AreEqual(StorageErrorCodes.LayerRejected,
                        Assert.ThrowsExactly<StorageException>(() => reader.VerifyPinnedRoots(TestContext.CancellationToken)).Code);
                }
                finally
                {
                    Directory.Delete(directory);
                }
            }
            finally
            {
                Directory.Move(original, directory);
            }

            reader.VerifyPinnedRoots(TestContext.CancellationToken);
        }

        async Task<string> CommitAsync(string activeKey, SnapshotKey key, SnapshotKey? ancestor)
        {
            var active = await test.Store.Snapshots.PrepareAsync(
                SnapshotKey.Create(activeKey), ancestor, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
            await using (active.ConfigureAwait(false))
            {
                using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
                {
                    await SnapshotStoreTests.WriteAsync(writer, "file", activeKey).ConfigureAwait(false);
                    writer.Complete();
                }

                _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
                return active.Id;
            }
        }
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-028 No-link merged snapshot file access")]
    [DataRow(StorageBackendKind.Reflink)]
    [DataRow(StorageBackendKind.Overlay)]
    public async Task Merged_file_consumer_is_bounded_nonreentrant_and_requires_complete_read(StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("consumer/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("consumer/active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "file", "content").ConfigureAwait(false);
                await SnapshotStoreTests.WriteAsync(writer, "empty", string.Empty).ConfigureAwait(false);
                writer.CreateSymlink("link", "file", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        using var output = new MemoryStream();
        reader.ConsumeFileMergedNoLinks("file", 7, (input, length) =>
        {
            Assert.AreEqual(7, length);
            Assert.IsFalse(input.CanSeek);
            _ = Assert.ThrowsExactly<InvalidOperationException>(() => reader.StatMergedNoLinks("file"));
            _ = Assert.ThrowsExactly<InvalidOperationException>(() => reader.VerifyPinnedRoots(TestContext.CancellationToken));
            _ = Assert.ThrowsExactly<InvalidOperationException>(() => reader.DisposeAsync().AsTask().GetAwaiter().GetResult());
            input.CopyTo(output);
        }, TestContext.CancellationToken);
        Assert.AreSequenceEqual("content"u8.ToArray(), output.ToArray());
        reader.ConsumeFileMergedNoLinks("empty", 0, static (input, length) =>
        {
            Assert.AreEqual(0, length);
            Assert.AreEqual(-1, input.ReadByte());
        }, TestContext.CancellationToken);
        Assert.AreEqual(StorageErrorCodes.IoFailed, Assert.ThrowsExactly<StorageException>(
            () => reader.ConsumeFileMergedNoLinks("file", 7, static (input, _) => _ = input.ReadByte(), TestContext.CancellationToken)).Code);
        Assert.AreEqual(SnapshotEntryType.RegularFile, reader.StatMergedNoLinks("file")!.Type);
        Assert.AreEqual(StorageErrorCodes.LimitExceeded, Assert.ThrowsExactly<StorageException>(
            () => reader.ConsumeFileMergedNoLinks("file", 6, static (_, _) => { }, TestContext.CancellationToken)).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.ConsumeFileMergedNoLinks("link", 7, static (_, _) => { }, TestContext.CancellationToken)).Code);
        Assert.AreEqual(StorageErrorCodes.NotFound, Assert.ThrowsExactly<StorageException>(
            () => reader.ConsumeFileMergedNoLinks("missing", 7, static (_, _) => { }, TestContext.CancellationToken)).Code);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<OperationCanceledException>(
            () => reader.ConsumeFileMergedNoLinks("file", 7, static (_, _) => { }, cancellation.Token));
        using var duringRead = new CancellationTokenSource();
        _ = Assert.ThrowsExactly<OperationCanceledException>(() =>
            reader.ConsumeFileMergedNoLinks("file", 7, (input, _) =>
            {
                _ = input.ReadByte();
                duringRead.Cancel();
                input.CopyTo(Stream.Null);
            }, duringRead.Token));
        Assert.AreEqual(SnapshotEntryType.RegularFile, reader.StatMergedNoLinks("file")!.Type);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-029 No-link merged snapshot directory listing")]
    public async Task Full_tree_merged_no_link_listing_rejects_links_and_enforces_limits()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("full-merged-list/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("full-merged-list/active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "dir/a", "a").ConfigureAwait(false);
                writer.CreateSymlink("link", "dir", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Check.Collection(reader.ListMergedNoLinks("dir", 1), name => Assert.AreEqual("a", name));
        Assert.AreEqual(StorageErrorCodes.LimitExceeded, Assert.ThrowsExactly<StorageException>(
            () => reader.ListMergedNoLinks("dir", 0)).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.ListMergedNoLinks("link", 10)).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.ListMergedNoLinks("link/a", 10)).Code);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-029 No-link merged snapshot directory listing")]
    public async Task Merged_no_link_listing_respects_visibility_and_rejects_directory_links()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("merged-list/parent");
        var key = SnapshotKey.Create("merged-list/child");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("merged-list/parent-active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "dir/inherited", "parent").ConfigureAwait(false);
                await SnapshotStoreTests.WriteAsync(writer, "dir/removed", "hidden").ConfigureAwait(false);
                writer.CreateDirectory("opaque", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "opaque/hidden", "hidden").ConfigureAwait(false);
                writer.CreateDirectory("masked", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "masked/hidden", "hidden").ConfigureAwait(false);
                writer.CreateSymlink("link", "dir", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(parent, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("merged-list/child-active"), parent, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (child.ConfigureAwait(false))
        {
            using (var writer = child.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "dir/upper", "child").ConfigureAwait(false);
                writer.Whiteout("dir/removed");
                writer.MarkOpaque("opaque");
                await SnapshotStoreTests.WriteAsync(writer, "opaque/visible", "child").ConfigureAwait(false);
                await SnapshotStoreTests.WriteAsync(writer, "masked", "file").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await child.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        Check.Collection(reader.ListMergedNoLinks("dir", 2),
            name => Assert.AreEqual("inherited", name),
            name => Assert.AreEqual("upper", name));
        Check.Collection(reader.ListMergedNoLinks("opaque", 1), name => Assert.AreEqual("visible", name));
        Assert.AreEqual(StorageErrorCodes.LimitExceeded, Assert.ThrowsExactly<StorageException>(
            () => reader.ListMergedNoLinks("dir", 1)).Code);
        Assert.AreEqual(StorageErrorCodes.NotFound, Assert.ThrowsExactly<StorageException>(
            () => reader.ListMergedNoLinks("missing", 10)).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.ListMergedNoLinks("masked", 10)).Code);
        Assert.IsNull(reader.StatMergedNoLinks("masked/hidden"));
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.ListMergedNoLinks("link", 10)).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.ListMergedNoLinks("link/child", 10)).Code);
        Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
            () => reader.ListNoLinks("dir", 10)).Code);
        var inUse = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.InUse, inUse.Code);
        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => reader.ListMergedNoLinks("dir", 10));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-028 No-link merged snapshot file access")]
    public async Task Merged_no_link_reads_respect_overlay_visibility_and_reject_links()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("merged-no-links/parent");
        var key = SnapshotKey.Create("merged-no-links/child");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("merged-no-links/parent-active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "dir/inherited", "parent").ConfigureAwait(false);
                await SnapshotStoreTests.WriteAsync(writer, "dir/changed", "before").ConfigureAwait(false);
                await SnapshotStoreTests.WriteAsync(writer, "dir/removed", "hidden").ConfigureAwait(false);
                writer.CreateDirectory("opaque", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "opaque/hidden", "hidden").ConfigureAwait(false);
                writer.CreateSymlink("parent-link", "dir", SnapshotStoreTests.File);
                writer.CreateSymlink("leaf-link", "dir/inherited", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(parent, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("merged-no-links/child-active"), parent, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (child.ConfigureAwait(false))
        {
            using (var writer = child.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "dir/changed", "after").ConfigureAwait(false);
                writer.Whiteout("dir/removed");
                writer.MarkOpaque("opaque");
                writer.Complete();
            }

            _ = await child.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        Assert.IsNull(reader.StatMergedNoLinks("dir/removed"));
        Assert.IsNull(reader.StatMergedNoLinks("opaque/hidden"));
        Assert.AreEqual(SnapshotEntryType.Symlink, reader.StatMergedNoLinks("leaf-link")!.Type);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.StatMergedNoLinks("parent-link/inherited")).Code);
        foreach (var (path, contents) in new[] { ("dir/inherited", "parent"), ("dir/changed", "after") })
        {
            using var output = new MemoryStream();
            Assert.AreEqual(contents.Length, reader.CopyFileMergedNoLinks(path, output, 100, TestContext.CancellationToken));
            Assert.AreSequenceEqual(System.Text.Encoding.UTF8.GetBytes(contents), output.ToArray());
            using var consumed = new MemoryStream();
            reader.ConsumeFileMergedNoLinks(path, 100, (input, _) => input.CopyTo(consumed), TestContext.CancellationToken);
            Assert.AreSequenceEqual(System.Text.Encoding.UTF8.GetBytes(contents), consumed.ToArray());
        }

        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.CopyFileMergedNoLinks("leaf-link", Stream.Null, 100, TestContext.CancellationToken)).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.CopyFileMergedNoLinks("parent-link/inherited", Stream.Null, 100, TestContext.CancellationToken)).Code);
        Assert.AreEqual(StorageErrorCodes.NotFound, Assert.ThrowsExactly<StorageException>(
            () => reader.CopyFileMergedNoLinks("dir/removed", Stream.Null, 100, TestContext.CancellationToken)).Code);
        Assert.AreEqual(StorageErrorCodes.NotFound, Assert.ThrowsExactly<StorageException>(
            () => reader.ConsumeFileMergedNoLinks("dir/removed", 100, static (_, _) => { }, TestContext.CancellationToken)).Code);
        Assert.AreEqual(StorageErrorCodes.LimitExceeded, Assert.ThrowsExactly<StorageException>(
            () => reader.CopyFileMergedNoLinks("dir/inherited", Stream.Null, 5, TestContext.CancellationToken)).Code);
        using (var cancellation = new CancellationTokenSource())
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            _ = Assert.ThrowsExactly<OperationCanceledException>(
                () => reader.CopyFileMergedNoLinks("dir/inherited", Stream.Null, 100, cancellation.Token));
        }

        using (var reentrant = new CallbackWriteStream(() =>
        {
            _ = Assert.ThrowsExactly<InvalidOperationException>(() => reader.StatMergedNoLinks("dir"));
            _ = Assert.ThrowsExactly<InvalidOperationException>(() => reader.DisposeAsync().AsTask().GetAwaiter().GetResult());
        }))
        {
            Assert.AreEqual(6, reader.CopyFileMergedNoLinks("dir/inherited", reentrant, 100, TestContext.CancellationToken));
        }

        var inUse = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.InUse, inUse.Code);
        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => reader.StatMergedNoLinks("dir"));
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => reader.CopyFileMergedNoLinks("dir/inherited", Stream.Null, 100, TestContext.CancellationToken));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-022 Leased full-tree snapshot reader")]
    public async Task Full_tree_reader_follows_contained_links_and_keeps_its_snapshot_leased()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("reader/parent");
        var key = SnapshotKey.Create("reader/child");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("reader/active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "dir/file", "inside").ConfigureAwait(false);
                await SnapshotStoreTests.WriteAsync(writer, "dir/removed", "old").ConfigureAwait(false);
                writer.CreateSymlink("link", "/dir/file", SnapshotStoreTests.File);
                writer.CreateSymlink("escape", "../../outside", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(parent, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("reader/child-active"), parent, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (child.ConfigureAwait(false))
        {
            using (var writer = child.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.Whiteout("dir/removed");
                writer.Complete();
            }

            _ = await child.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);

        var entry = Assert.IsExactInstanceOfType<SnapshotReadEntry>(reader.Stat("link"));
        Assert.AreEqual(SnapshotEntryType.Symlink, entry.Type);
        Assert.AreEqual("/dir/file", entry.LinkTarget);
        Assert.AreSequenceEqual("inside"u8.ToArray(), reader.ReadFile("link", 6));
        Assert.IsNull(reader.Stat("missing"));
        Assert.IsNull(reader.Stat("dir/removed"));
        Check.Collection(reader.List("", 3),
            name => Assert.AreEqual("dir", name),
            name => Assert.AreEqual("escape", name),
            name => Assert.AreEqual("link", name));
        Assert.AreEqual(StorageErrorCodes.NotFound, Assert.ThrowsExactly<StorageException>(
            () => reader.ReadFile("escape", 100)).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.ReadFile("../outside", 100)).Code);
        Assert.AreEqual(StorageErrorCodes.LimitExceeded, Assert.ThrowsExactly<StorageException>(
            () => reader.ReadFile("dir/file", 5)).Code);
        var inUse = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.InUse, inUse.Code);

        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => reader.Stat(""));
        await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
        await test.Store.Snapshots.RemoveAsync(parent, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-022 Leased full-tree snapshot reader")]
    public async Task Advisory_and_missing_or_active_snapshots_are_rejected_without_leases()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("reader/active");
        var active = await test.Store.Snapshots.PrepareAsync(key, null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var activeScope = active.ConfigureAwait(false);
        var before = Lease.ReadLive(test.Store.Layout, removeDead: false, onDead: null).Snapshots;
        var leaseCount = Trees.Fs.ReadDirectory(test.Store.Layout.Leases).Count;

        foreach (var target in new[] { key, SnapshotKey.Create("reader/missing") })
        {
            var error = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
                await test.Store.Snapshots.OpenReaderAsync(target, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.AreEqual(StorageErrorCodes.NotFound, error.Code);
        }

        Assert.IsTrue(before.SetEquals(Lease.ReadLive(test.Store.Layout, removeDead: false, onDead: null).Snapshots));
        Assert.HasCount(leaseCount, Trees.Fs.ReadDirectory(test.Store.Layout.Leases));
        using (var cancellation = new CancellationTokenSource())
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            _ = await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
                await test.Store.Snapshots.OpenReaderAsync(key, cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
        }

        Assert.HasCount(leaseCount, Trees.Fs.ReadDirectory(test.Store.Layout.Leases));

        var advisory = await TestStore.CreateAsync(configure: options => options with { Immutability = LayerImmutability.Advisory }).ConfigureAwait(false);
        await using var advisoryScope = advisory.ConfigureAwait(false);
        var unsupported = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await advisory.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.Unsupported, unsupported.Code);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-023 Leased overlay snapshot reader")]
    public async Task Overlay_reader_merges_layers_and_resolves_links_in_the_merged_tree()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("overlay/parent");
        var key = SnapshotKey.Create("overlay/child");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("overlay/parent-build"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("merged", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "merged/inherited", "parent").ConfigureAwait(false);
                await SnapshotStoreTests.WriteAsync(writer, "merged/removed", "removed").ConfigureAwait(false);
                writer.CreateDirectory("opaque", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "opaque/hidden", "hidden").ConfigureAwait(false);
                writer.CreateDirectory("masked", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "masked/hidden", "hidden").ConfigureAwait(false);
                writer.CreateSymlink("alias", "/merged/inherited", SnapshotStoreTests.File);
                writer.CreateSymlink("linkdir", "/merged", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(parent, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("overlay/child-build"), parent, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (child.ConfigureAwait(false))
        {
            using (var writer = child.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "merged/added", "child").ConfigureAwait(false);
                writer.Whiteout("merged/removed");
                writer.MarkOpaque("opaque");
                await SnapshotStoreTests.WriteAsync(writer, "opaque/added", "opaque").ConfigureAwait(false);
                await SnapshotStoreTests.WriteAsync(writer, "masked", "file").ConfigureAwait(false);
                writer.CreateSymlink("cross-layer", "/merged/inherited", SnapshotStoreTests.File);
                writer.CreateSymlink("escape", "../../outside", SnapshotStoreTests.File);
                writer.CreateSymlink("loop-a", "loop-b", SnapshotStoreTests.File);
                writer.CreateSymlink("loop-b", "loop-a", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await child.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        Assert.AreSequenceEqual("parent"u8.ToArray(), reader.ReadFile("alias", 6));
        Assert.AreSequenceEqual("parent"u8.ToArray(), reader.ReadFile("cross-layer", 6));
        Assert.AreSequenceEqual("child"u8.ToArray(), reader.ReadFile("merged/added", 5));
        Assert.AreSequenceEqual("child"u8.ToArray(), reader.ReadFile("linkdir/added", 5));
        Assert.IsNull(reader.Stat("merged/removed"));
        Assert.IsNull(reader.Stat("opaque/hidden"));
        Assert.IsNull(reader.Stat("masked/hidden"));
        Assert.AreEqual(SnapshotEntryType.Symlink, reader.Stat("cross-layer")!.Type);
        Check.Collection(reader.List("merged", 2),
            name => Assert.AreEqual("added", name),
            name => Assert.AreEqual("inherited", name));
        Check.Collection(reader.List("opaque", 1), name => Assert.AreEqual("added", name));
        Assert.AreEqual(StorageErrorCodes.LimitExceeded, Assert.ThrowsExactly<StorageException>(
            () => reader.List("merged", 1)).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.ReadFile("loop-a", 100)).Code);
        Assert.AreEqual(StorageErrorCodes.NotFound, Assert.ThrowsExactly<StorageException>(
            () => reader.ReadFile("escape", 100)).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.Stat("../outside")).Code);
        var inUse = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.InUse, inUse.Code);

        await reader.DisposeAsync().ConfigureAwait(false);
        await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
        await test.Store.Snapshots.RemoveAsync(parent, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-023 Leased overlay snapshot reader")]
    public async Task Overlay_reader_rejects_an_unsupported_opaque_attribute()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("overlay/invalid");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("overlay/invalid-build"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                writer.Complete();
            }

            using (var root = active.OpenData())
            using (var directory = Trees.Fs.OpenDirectory(root, "dir"))
            {
                Trees.Xattrs.Set(directory, string.Empty,
                    test.Store.IsRootless ? "user.overlay.opaque" : "trusted.overlay.opaque", "x"u8);
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.Stat("dir")).Code);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-026 No-link streamed full-tree file reads")]
    public async Task Streamed_full_tree_copy_uses_lease_and_rejects_overlay()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("stream/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("stream/active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "file", "content").ConfigureAwait(false);
                writer.CreateSymlink("link", "file", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        using var output = new MemoryStream();
        Assert.AreEqual(7, reader.CopyFileNoLinks("file", output, 7, TestContext.CancellationToken));
        Assert.AreSequenceEqual("content"u8.ToArray(), output.ToArray());
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.CopyFileNoLinks("link", Stream.Null, 7, TestContext.CancellationToken)).Code);
        using var reentrant = new CallbackWriteStream(() =>
        {
            _ = Assert.ThrowsExactly<InvalidOperationException>(() => reader.Stat("file"));
            _ = Assert.ThrowsExactly<InvalidOperationException>(() => reader.DisposeAsync().AsTask().GetAwaiter().GetResult());
            _ = Task.Run(() => Assert.ThrowsExactly<InvalidOperationException>(() => reader.Stat("file")))
                .WaitAsync(TimeSpan.FromSeconds(2), TestContext.CancellationToken).GetAwaiter().GetResult();
        });
        Assert.AreEqual(7, reader.CopyFileNoLinks("file", reentrant, 7, TestContext.CancellationToken));
        var inUse = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.InUse, inUse.Code);
        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => reader.CopyFileNoLinks("file", Stream.Null, 7, TestContext.CancellationToken));
        await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);

        var overlay = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var overlayScope = overlay.ConfigureAwait(false);
        var overlayKey = SnapshotKey.Create("stream/overlay");
        var overlayActive = await overlay.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("stream/overlay-active"), null, null, overlay.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (overlayActive.ConfigureAwait(false))
        {
            using (var writer = overlayActive.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "file", "content").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await overlayActive.CommitAsync(overlayKey, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var overlayReader = await overlay.Store.Snapshots.OpenReaderAsync(overlayKey, TestContext.CancellationToken).ConfigureAwait(false);
        await using var overlayReaderScope = overlayReader.ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
            () => overlayReader.CopyFileNoLinks("file", Stream.Null, 7, TestContext.CancellationToken)).Code);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-027 No-link full-tree metadata and directory listing")]
    public async Task No_link_full_tree_metadata_includes_file_modification_time()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("no-links/mtime");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("no-links/mtime-active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "file", "content").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Assert.AreEqual(SnapshotStoreTests.File.ModifiedTime, reader.StatNoLinks("file")?.ModifiedTime);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-027 No-link full-tree metadata and directory listing")]
    public async Task No_link_full_tree_inspection_rejects_overlay()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("no-links/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("no-links/active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "dir/file", "content").ConfigureAwait(false);
                writer.CreateSymlink("dir/link", "file", SnapshotStoreTests.File);
                writer.CreateSymlink("parent-link", "dir", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Assert.AreEqual(SnapshotEntryType.Symlink, reader.StatNoLinks("dir/link")!.Type);
        Check.Collection(reader.ListNoLinks("dir", 2),
            name => Assert.AreEqual("file", name),
            name => Assert.AreEqual("link", name));
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.StatNoLinks("parent-link/file")).Code);

        var overlay = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var overlayScope = overlay.ConfigureAwait(false);
        var overlayKey = SnapshotKey.Create("no-links/overlay");
        var overlayActive = await overlay.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("no-links/overlay-active"), null, null, overlay.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (overlayActive.ConfigureAwait(false))
        {
            using (var writer = overlayActive.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                writer.Complete();
            }

            _ = await overlayActive.CommitAsync(overlayKey, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var overlayReader = await overlay.Store.Snapshots.OpenReaderAsync(overlayKey, TestContext.CancellationToken).ConfigureAwait(false);
        await using var overlayReaderScope = overlayReader.ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
            () => overlayReader.StatNoLinks("dir")).Code);
        Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
            () => overlayReader.ListNoLinks("dir", 2)).Code);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-034 Selected entry pin verification")]
    public async Task Selected_entry_pins_reject_replacement_and_recover_after_restoration()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("entry-pins/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("entry-pins/active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        var id = active.Id;
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "dir/file", "content").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Assert.IsTrue(reader.SupportsPinnedEntryVerification);
        using var file = reader.OpenFileHandleNoLinks("dir/file");
        using var directory = reader.OpenDirectoryHandleNoLinks("dir");
        reader.VerifyPinnedEntry("dir/file", file, SnapshotEntryType.RegularFile, TestContext.CancellationToken);
        reader.VerifyPinnedEntry("dir", directory, SnapshotEntryType.Directory, TestContext.CancellationToken);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.VerifyPinnedEntry("dir", file, SnapshotEntryType.Directory, TestContext.CancellationToken)).Code);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<OperationCanceledException>(
            () => reader.VerifyPinnedEntry("dir/file", file, SnapshotEntryType.RegularFile, cancellation.Token));

        var data = Path.Combine(test.Directory, "store", "snapshots", id, StorageBackend.DataName);
        var path = Path.Combine(data, "dir", "file");
        var saved = Path.Combine(data, "dir", "saved");
        File.Move(path, saved);
        try
        {
            await File.WriteAllTextAsync(path, "content", TestContext.CancellationToken).ConfigureAwait(false);
            Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
                () => reader.VerifyPinnedEntry("dir/file", file, SnapshotEntryType.RegularFile, TestContext.CancellationToken)).Code);
            File.Delete(path);
            _ = File.CreateSymbolicLink(path, "saved");
            Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
                () => reader.VerifyPinnedEntry("dir/file", file, SnapshotEntryType.RegularFile, TestContext.CancellationToken)).Code);
        }
        finally
        {
            File.Delete(path);
            File.Move(saved, path);
        }

        reader.VerifyPinnedEntry("dir/file", file, SnapshotEntryType.RegularFile, TestContext.CancellationToken);
        var dir = Path.Combine(data, "dir");
        var savedDir = Path.Combine(data, "saved-dir");
        Directory.Move(dir, savedDir);
        try
        {
            _ = Directory.CreateDirectory(dir);
            Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
                () => reader.VerifyPinnedEntry("dir", directory, SnapshotEntryType.Directory, TestContext.CancellationToken)).Code);
        }
        finally
        {
            Directory.Delete(dir);
            Directory.Move(savedDir, dir);
        }

        reader.VerifyPinnedEntry("dir", directory, SnapshotEntryType.Directory, TestContext.CancellationToken);
        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(
            () => reader.VerifyPinnedEntry("dir", directory, SnapshotEntryType.Directory, TestContext.CancellationToken));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-031 No-link full-tree entry handles")]
    public async Task Full_tree_entry_handles_are_contained_typed_and_leased()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("pins/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pins/active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "dir/file", "content").ConfigureAwait(false);
                writer.CreateSymlink("dir/link", "file", SnapshotStoreTests.File);
                writer.CreateSymlink("parent-link", "dir", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        using var file = reader.OpenFileHandleNoLinks("dir/file");
        using var directory = reader.OpenDirectoryHandleNoLinks("dir");
        Assert.AreEqual("content", await File.ReadAllTextAsync($"/proc/self/fd/{file.DangerousGetHandle()}", TestContext.CancellationToken).ConfigureAwait(false));
        Assert.Contains("file", Directory.GetFiles($"/proc/self/fd/{directory.DangerousGetHandle()}").Select(Path.GetFileName));
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.OpenFileHandleNoLinks("dir/link")).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.OpenFileHandleNoLinks("parent-link/file")).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.OpenFileHandleNoLinks("dir")).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.OpenDirectoryHandleNoLinks("dir/file")).Code);
        Assert.AreEqual(StorageErrorCodes.LayerRejected, Assert.ThrowsExactly<StorageException>(
            () => reader.OpenFileHandleNoLinks("../dir/file")).Code);
        Assert.AreEqual(StorageErrorCodes.NotFound, Assert.ThrowsExactly<StorageException>(
            () => reader.OpenFileHandleNoLinks("missing")).Code);
        var inUse = await Assert.ThrowsExactlyAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.AreEqual(StorageErrorCodes.InUse, inUse.Code);
        file.Dispose();
        directory.Dispose();
        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => reader.OpenFileHandleNoLinks("dir/file"));
        await test.Store.Snapshots.RemoveAsync(key, cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-031 No-link full-tree entry handles")]
    public async Task Entry_handles_reject_delta_tree_snapshots()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("pins/overlay");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pins/overlay-active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "file", "content").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Assert.IsFalse(reader.SupportsPinnedEntryVerification);
        Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
            () => reader.OpenFileHandleNoLinks("file")).Code);
        Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
            () => reader.OpenDirectoryHandleNoLinks("")).Code);
    }

    public TestContext TestContext { get; set; } = null!;
}
