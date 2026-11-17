namespace Mauve.Storage.Tests;

public sealed class SnapshotReaderTests
{
    [FeatureFact("FEAT-21", "FEAT-21-029")]
    public async Task Full_tree_merged_no_link_listing_rejects_links_and_enforces_limits()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("full-merged-list/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("full-merged-list/active"), null, null, test.Lease).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "dir/a", "a").ConfigureAwait(false);
                writer.CreateSymlink("link", "dir", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(key).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Assert.Collection(reader.ListMergedNoLinks("dir", 1), name => Assert.Equal("a", name));
        Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
            () => reader.ListMergedNoLinks("dir", 0)).Code);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.ListMergedNoLinks("link", 10)).Code);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.ListMergedNoLinks("link/a", 10)).Code);
    }

    [FeatureFact("FEAT-21", "FEAT-21-029")]
    public async Task Merged_no_link_listing_respects_visibility_and_rejects_directory_links()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("merged-list/parent");
        var key = SnapshotKey.Create("merged-list/child");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("merged-list/parent-active"), null, null, test.Lease).ConfigureAwait(false);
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

            _ = await active.CommitAsync(parent).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("merged-list/child-active"), parent, null, test.Lease).ConfigureAwait(false);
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

            _ = await child.CommitAsync(key).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        Assert.Collection(reader.ListMergedNoLinks("dir", 2),
            name => Assert.Equal("inherited", name),
            name => Assert.Equal("upper", name));
        Assert.Collection(reader.ListMergedNoLinks("opaque", 1), name => Assert.Equal("visible", name));
        Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
            () => reader.ListMergedNoLinks("dir", 1)).Code);
        Assert.Equal(StorageErrorCodes.NotFound, Assert.Throws<StorageException>(
            () => reader.ListMergedNoLinks("missing", 10)).Code);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.ListMergedNoLinks("masked", 10)).Code);
        Assert.Null(reader.StatMergedNoLinks("masked/hidden"));
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.ListMergedNoLinks("link", 10)).Code);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.ListMergedNoLinks("link/child", 10)).Code);
        Assert.Equal(StorageErrorCodes.Unsupported, Assert.Throws<StorageException>(
            () => reader.ListNoLinks("dir", 10)).Code);
        var inUse = await Assert.ThrowsAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.InUse, inUse.Code);
        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.Throws<ObjectDisposedException>(() => reader.ListMergedNoLinks("dir", 10));
    }

    [FeatureFact("FEAT-21", "FEAT-21-028")]
    public async Task Merged_no_link_reads_respect_overlay_visibility_and_reject_links()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("merged-no-links/parent");
        var key = SnapshotKey.Create("merged-no-links/child");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("merged-no-links/parent-active"), null, null, test.Lease).ConfigureAwait(false);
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

            _ = await active.CommitAsync(parent).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("merged-no-links/child-active"), parent, null, test.Lease).ConfigureAwait(false);
        await using (child.ConfigureAwait(false))
        {
            using (var writer = child.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "dir/changed", "after").ConfigureAwait(false);
                writer.Whiteout("dir/removed");
                writer.MarkOpaque("opaque");
                writer.Complete();
            }

            _ = await child.CommitAsync(key).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        Assert.Null(reader.StatMergedNoLinks("dir/removed"));
        Assert.Null(reader.StatMergedNoLinks("opaque/hidden"));
        Assert.Equal(SnapshotEntryType.Symlink, reader.StatMergedNoLinks("leaf-link")!.Type);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.StatMergedNoLinks("parent-link/inherited")).Code);
        foreach (var (path, contents) in new[] { ("dir/inherited", "parent"), ("dir/changed", "after") })
        {
            using var output = new MemoryStream();
            Assert.Equal(contents.Length, reader.CopyFileMergedNoLinks(path, output, 100));
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(contents), output.ToArray());
        }

        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.CopyFileMergedNoLinks("leaf-link", Stream.Null, 100)).Code);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.CopyFileMergedNoLinks("parent-link/inherited", Stream.Null, 100)).Code);
        Assert.Equal(StorageErrorCodes.NotFound, Assert.Throws<StorageException>(
            () => reader.CopyFileMergedNoLinks("dir/removed", Stream.Null, 100)).Code);
        Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
            () => reader.CopyFileMergedNoLinks("dir/inherited", Stream.Null, 5)).Code);
        using (var cancellation = new CancellationTokenSource())
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            _ = Assert.Throws<OperationCanceledException>(
                () => reader.CopyFileMergedNoLinks("dir/inherited", Stream.Null, 100, cancellation.Token));
        }

        using (var reentrant = new CallbackWriteStream(() =>
        {
            _ = Assert.Throws<InvalidOperationException>(() => reader.StatMergedNoLinks("dir"));
            _ = Assert.Throws<InvalidOperationException>(() => reader.DisposeAsync().AsTask().GetAwaiter().GetResult());
        }))
        {
            Assert.Equal(6, reader.CopyFileMergedNoLinks("dir/inherited", reentrant, 100));
        }

        var inUse = await Assert.ThrowsAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.InUse, inUse.Code);
        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.Throws<ObjectDisposedException>(() => reader.StatMergedNoLinks("dir"));
        _ = Assert.Throws<ObjectDisposedException>(() => reader.CopyFileMergedNoLinks("dir/inherited", Stream.Null, 100));
    }

    [FeatureFact("FEAT-21", "FEAT-21-022")]
    public async Task Full_tree_reader_follows_contained_links_and_keeps_its_snapshot_leased()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("reader/parent");
        var key = SnapshotKey.Create("reader/child");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("reader/active"), null, null, test.Lease).ConfigureAwait(false);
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

            _ = await active.CommitAsync(parent).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("reader/child-active"), parent, null, test.Lease).ConfigureAwait(false);
        await using (child.ConfigureAwait(false))
        {
            using (var writer = child.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.Whiteout("dir/removed");
                writer.Complete();
            }

            _ = await child.CommitAsync(key).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);

        var entry = Assert.IsType<SnapshotReadEntry>(reader.Stat("link"));
        Assert.Equal(SnapshotEntryType.Symlink, entry.Type);
        Assert.Equal("/dir/file", entry.LinkTarget);
        Assert.Equal("inside"u8.ToArray(), reader.ReadFile("link", 6));
        Assert.Null(reader.Stat("missing"));
        Assert.Null(reader.Stat("dir/removed"));
        Assert.Collection(reader.List("", 3),
            name => Assert.Equal("dir", name),
            name => Assert.Equal("escape", name),
            name => Assert.Equal("link", name));
        Assert.Equal(StorageErrorCodes.NotFound, Assert.Throws<StorageException>(
            () => reader.ReadFile("escape", 100)).Code);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.ReadFile("../outside", 100)).Code);
        Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
            () => reader.ReadFile("dir/file", 5)).Code);
        var inUse = await Assert.ThrowsAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.InUse, inUse.Code);

        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.Throws<ObjectDisposedException>(() => reader.Stat(""));
        await test.Store.Snapshots.RemoveAsync(key).ConfigureAwait(false);
        await test.Store.Snapshots.RemoveAsync(parent).ConfigureAwait(false);
    }

    [FeatureFact("FEAT-21", "FEAT-21-022")]
    public async Task Advisory_and_missing_or_active_snapshots_are_rejected_without_leases()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("reader/active");
        var active = await test.Store.Snapshots.PrepareAsync(key, null, null, test.Lease).ConfigureAwait(false);
        await using var activeScope = active.ConfigureAwait(false);
        var before = Lease.ReadLive(test.Store.Layout, removeDead: false, onDead: null).Snapshots;
        var leaseCount = Trees.Fs.ReadDirectory(test.Store.Layout.Leases).Count;

        foreach (var target in new[] { key, SnapshotKey.Create("reader/missing") })
        {
            var error = await Assert.ThrowsAsync<StorageException>(async () =>
                await test.Store.Snapshots.OpenReaderAsync(target).ConfigureAwait(false)).ConfigureAwait(false);
            Assert.Equal(StorageErrorCodes.NotFound, error.Code);
        }

        Assert.True(before.SetEquals(Lease.ReadLive(test.Store.Layout, removeDead: false, onDead: null).Snapshots));
        Assert.Equal(leaseCount, Trees.Fs.ReadDirectory(test.Store.Layout.Leases).Count);
        using (var cancellation = new CancellationTokenSource())
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await test.Store.Snapshots.OpenReaderAsync(key, cancellation.Token).ConfigureAwait(false)).ConfigureAwait(false);
        }

        Assert.Equal(leaseCount, Trees.Fs.ReadDirectory(test.Store.Layout.Leases).Count);

        var advisory = await TestStore.CreateAsync(configure: options => options with { Immutability = LayerImmutability.Advisory }).ConfigureAwait(false);
        await using var advisoryScope = advisory.ConfigureAwait(false);
        var unsupported = await Assert.ThrowsAsync<StorageException>(async () =>
            await advisory.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.Unsupported, unsupported.Code);
    }

    [FeatureFact("FEAT-21", "FEAT-21-023")]
    public async Task Overlay_reader_merges_layers_and_resolves_links_in_the_merged_tree()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = SnapshotKey.Create("overlay/parent");
        var key = SnapshotKey.Create("overlay/child");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("overlay/parent-build"), null, null, test.Lease).ConfigureAwait(false);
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

            _ = await active.CommitAsync(parent).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("overlay/child-build"), parent, null, test.Lease).ConfigureAwait(false);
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

            _ = await child.CommitAsync(key).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        Assert.Equal("parent"u8.ToArray(), reader.ReadFile("alias", 6));
        Assert.Equal("parent"u8.ToArray(), reader.ReadFile("cross-layer", 6));
        Assert.Equal("child"u8.ToArray(), reader.ReadFile("merged/added", 5));
        Assert.Equal("child"u8.ToArray(), reader.ReadFile("linkdir/added", 5));
        Assert.Null(reader.Stat("merged/removed"));
        Assert.Null(reader.Stat("opaque/hidden"));
        Assert.Null(reader.Stat("masked/hidden"));
        Assert.Equal(SnapshotEntryType.Symlink, reader.Stat("cross-layer")!.Type);
        Assert.Collection(reader.List("merged", 2),
            name => Assert.Equal("added", name),
            name => Assert.Equal("inherited", name));
        Assert.Collection(reader.List("opaque", 1), name => Assert.Equal("added", name));
        Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
            () => reader.List("merged", 1)).Code);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.ReadFile("loop-a", 100)).Code);
        Assert.Equal(StorageErrorCodes.NotFound, Assert.Throws<StorageException>(
            () => reader.ReadFile("escape", 100)).Code);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.Stat("../outside")).Code);
        var inUse = await Assert.ThrowsAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.InUse, inUse.Code);

        await reader.DisposeAsync().ConfigureAwait(false);
        await test.Store.Snapshots.RemoveAsync(key).ConfigureAwait(false);
        await test.Store.Snapshots.RemoveAsync(parent).ConfigureAwait(false);
    }

    [FeatureFact("FEAT-21", "FEAT-21-023")]
    public async Task Overlay_reader_rejects_an_unsupported_opaque_attribute()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("overlay/invalid");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("overlay/invalid-build"), null, null, test.Lease).ConfigureAwait(false);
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

            _ = await active.CommitAsync(key).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.Stat("dir")).Code);
    }

    [FeatureFact("FEAT-21", "FEAT-21-026")]
    public async Task Streamed_full_tree_copy_uses_lease_and_rejects_overlay()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("stream/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("stream/active"), null, null, test.Lease).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "file", "content").ConfigureAwait(false);
                writer.CreateSymlink("link", "file", SnapshotStoreTests.File);
                writer.Complete();
            }

            _ = await active.CommitAsync(key).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        await test.Lease.DisposeAsync().ConfigureAwait(false);
        using var output = new MemoryStream();
        Assert.Equal(7, reader.CopyFileNoLinks("file", output, 7));
        Assert.Equal("content"u8.ToArray(), output.ToArray());
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.CopyFileNoLinks("link", Stream.Null, 7)).Code);
        using var reentrant = new CallbackWriteStream(() =>
        {
            _ = Assert.Throws<InvalidOperationException>(() => reader.Stat("file"));
            _ = Assert.Throws<InvalidOperationException>(() => reader.DisposeAsync().AsTask().GetAwaiter().GetResult());
            _ = Task.Run(() => Assert.Throws<InvalidOperationException>(() => reader.Stat("file")))
                .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        });
        Assert.Equal(7, reader.CopyFileNoLinks("file", reentrant, 7));
        var inUse = await Assert.ThrowsAsync<StorageException>(async () =>
            await test.Store.Snapshots.RemoveAsync(key).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.InUse, inUse.Code);
        await reader.DisposeAsync().ConfigureAwait(false);
        _ = Assert.Throws<ObjectDisposedException>(() => reader.CopyFileNoLinks("file", Stream.Null, 7));
        await test.Store.Snapshots.RemoveAsync(key).ConfigureAwait(false);

        var overlay = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var overlayScope = overlay.ConfigureAwait(false);
        var overlayKey = SnapshotKey.Create("stream/overlay");
        var overlayActive = await overlay.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("stream/overlay-active"), null, null, overlay.Lease).ConfigureAwait(false);
        await using (overlayActive.ConfigureAwait(false))
        {
            using (var writer = overlayActive.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "file", "content").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await overlayActive.CommitAsync(overlayKey).ConfigureAwait(false);
        }

        var overlayReader = await overlay.Store.Snapshots.OpenReaderAsync(overlayKey).ConfigureAwait(false);
        await using var overlayReaderScope = overlayReader.ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.Unsupported, Assert.Throws<StorageException>(
            () => overlayReader.CopyFileNoLinks("file", Stream.Null, 7)).Code);
    }

    [FeatureFact("FEAT-21", "FEAT-21-027")]
    public async Task No_link_full_tree_inspection_rejects_overlay()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("no-links/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("no-links/active"), null, null, test.Lease).ConfigureAwait(false);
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

            _ = await active.CommitAsync(key).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Assert.Equal(SnapshotEntryType.Symlink, reader.StatNoLinks("dir/link")!.Type);
        Assert.Collection(reader.ListNoLinks("dir", 2),
            name => Assert.Equal("file", name),
            name => Assert.Equal("link", name));
        Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
            () => reader.StatNoLinks("parent-link/file")).Code);

        var overlay = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var overlayScope = overlay.ConfigureAwait(false);
        var overlayKey = SnapshotKey.Create("no-links/overlay");
        var overlayActive = await overlay.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("no-links/overlay-active"), null, null, overlay.Lease).ConfigureAwait(false);
        await using (overlayActive.ConfigureAwait(false))
        {
            using (var writer = overlayActive.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                writer.Complete();
            }

            _ = await overlayActive.CommitAsync(overlayKey).ConfigureAwait(false);
        }

        var overlayReader = await overlay.Store.Snapshots.OpenReaderAsync(overlayKey).ConfigureAwait(false);
        await using var overlayReaderScope = overlayReader.ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.Unsupported, Assert.Throws<StorageException>(
            () => overlayReader.StatNoLinks("dir")).Code);
        Assert.Equal(StorageErrorCodes.Unsupported, Assert.Throws<StorageException>(
            () => overlayReader.ListNoLinks("dir", 2)).Code);
    }
}
