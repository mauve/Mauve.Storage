using System.Diagnostics;
using Mauve.Storage.Btrfs;
using Mauve.Storage.Interop;
using Mauve.Storage.Oci;
using Mauve.Storage.Trees;

namespace Mauve.Storage.Tests;

/// <summary>
/// Privileged-lane evidence (<c>MAUVE_STORAGE_PRIVILEGED_TESTS=1</c> as uid 0): stores on loopback btrfs, XFS, and
/// ext4 (project quota) filesystems, read-only btrfs commits, quota enforcement, real overlay mounts, and
/// full-fidelity ownership. Each test formats and mounts its own image and removes it afterwards.
/// </summary>
public sealed class PrivilegedStorageTests
{
    private const long ImageBytes = 512L * 1024 * 1024; // mkfs.xfs requires more than 300 MB; the image is sparse.
    private const long QuotaBytes = 1024 * 1024;

    [Theory(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-034")]
    [InlineData(StorageBackendKind.Btrfs)]
    [InlineData(StorageBackendKind.Reflink)]
    public async Task Entry_pin_comparison_is_not_supported_on_btrfs(StorageBackendKind backend)
    {
        using var fileSystem = LoopbackFileSystem.Create("btrfs", ["mkfs.btrfs", "-q"], "");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("entry-pin/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("entry-pin/active"), null, null, test.Lease).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                await SnapshotStoreTests.WriteAsync(writer, "file", "content").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(key).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        using var file = reader.OpenFileHandleNoLinks("file");
        Assert.False(reader.SupportsPinnedEntryVerification);
        Assert.Equal(StorageErrorCodes.Unsupported, Assert.Throws<StorageException>(
            () => reader.VerifyPinnedEntry("file", file, SnapshotEntryType.RegularFile)).Code);
    }

    [Theory(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-032")]
    [InlineData("ext4", StorageBackendKind.Overlay)]
    [InlineData("btrfs", StorageBackendKind.Btrfs)]
    public async Task Pinned_reader_rejects_another_filesystem_with_the_same_inode(string fileSystem, StorageBackendKind backend)
    {
        using var firstFileSystem = LoopbackFileSystem.Create(fileSystem, ["mkfs." + fileSystem, "-q"], "");
        using var secondFileSystem = LoopbackFileSystem.Create(fileSystem, ["mkfs." + fileSystem, "-q"], "");
        var first = await TestStore.CreateAsync(firstFileSystem.MountPoint, backend).ConfigureAwait(false);
        await using var firstScope = first.ConfigureAwait(false);
        var second = await TestStore.CreateAsync(secondFileSystem.MountPoint, backend).ConfigureAwait(false);
        await using var secondScope = second.ConfigureAwait(false);
        var key = SnapshotKey.Create("cross-filesystem/committed");
        var firstId = await CommitAsync(first, key, "first").ConfigureAwait(false);
        var secondId = await CommitAsync(second, key, "second").ConfigureAwait(false);
        using var firstRoot = Fs.OpenDirectory(first.Store.Layout.Snapshots, firstId + "/" + StorageBackend.DataName);
        using var secondRoot = Fs.OpenDirectory(second.Store.Layout.Snapshots, secondId + "/" + StorageBackend.DataName);
        Assert.Equal(0, LibC.StatxAt(firstRoot.Value, string.Empty, LibC.AtEmptyPath, out var firstStat));
        Assert.Equal(0, LibC.StatxAt(secondRoot.Value, string.Empty, LibC.AtEmptyPath, out var secondStat));
        Assert.Equal(firstStat.Inode, secondStat.Inode);
        Assert.NotEqual(
            (firstStat.FileSystemMajor, firstStat.FileSystemMinor),
            (secondStat.FileSystemMajor, secondStat.FileSystemMinor));
        if (backend == StorageBackendKind.Btrfs)
        {
            Assert.Equal(BtrfsInterop.SubvolumeId(firstRoot), BtrfsInterop.SubvolumeId(secondRoot));
        }

        var reader = await first.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        var view = await first.Store.Snapshots.ViewAsync(
            SnapshotKey.Create("cross-filesystem/view"), key, first.Lease).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        using var mount = view.OpenPinnedMountPlan();
        var otherView = await second.Store.Snapshots.ViewAsync(
            SnapshotKey.Create("cross-filesystem/view"), key, second.Lease).ConfigureAwait(false);
        await using var otherViewScope = otherView.ConfigureAwait(false);
        using var otherMount = otherView.OpenPinnedMountPlan();

        reader.VerifyPinnedRoots(mount);
        Assert.Equal(StorageErrorCodes.LayerRejected,
            Assert.Throws<StorageException>(() => reader.VerifyPinnedRoots(otherMount)).Code);
        Assert.Equal("first"u8.ToArray(), reader.ReadFile("file", 5));
        reader.VerifyPinnedRoots(mount);

        static async Task<string> CommitAsync(TestStore test, SnapshotKey committedKey, string content)
        {
            var active = await test.Store.Snapshots.PrepareAsync(
                SnapshotKey.Create("cross-filesystem/active"), null, null, test.Lease).ConfigureAwait(false);
            await using (active.ConfigureAwait(false))
            {
                using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
                {
                    await SnapshotStoreTests.WriteAsync(writer, "file", content).ConfigureAwait(false);
                    writer.Complete();
                }

                _ = await active.CommitAsync(committedKey).ConfigureAwait(false);
                return active.Id;
            }
        }
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-032")]
    public async Task Btrfs_pin_verification_distinguishes_subvolumes_with_the_same_inode()
    {
        using var fileSystem = LoopbackFileSystem.Create("btrfs", ["mkfs.btrfs", "-q"], "");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Btrfs).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("pin-check");
        var id = await CommitAsync("pin-check-active", key, "content").ConfigureAwait(false);
        var otherKey = SnapshotKey.Create("pin-check-other");
        var otherId = await CommitAsync("pin-check-other-active", otherKey, "different").ConfigureAwait(false);
        using var root = Fs.OpenDirectory(test.Store.Layout.Snapshots, id + "/" + StorageBackend.DataName);
        using var otherRoot = Fs.OpenDirectory(test.Store.Layout.Snapshots, otherId + "/" + StorageBackend.DataName);
        var rootStat = Fs.Fstat(root);
        var otherStat = Fs.Fstat(otherRoot);
        Assert.NotEqual(id, otherId);
        Assert.Equal(rootStat.Inode, otherStat.Inode);
        var rootSubvolumeId = BtrfsInterop.SubvolumeId(root);
        var otherSubvolumeId = BtrfsInterop.SubvolumeId(otherRoot);
        Assert.NotEqual(rootSubvolumeId, otherSubvolumeId);
        Assert.False(BtrfsStorageBackend.SameSubvolumeRoot(rootStat, rootSubvolumeId, otherStat, otherSubvolumeId));
        var sameFilesystemIdentity = otherStat with
        {
            FileSystemMajor = rootStat.FileSystemMajor,
            FileSystemMinor = rootStat.FileSystemMinor,
        };
        Assert.False(BtrfsStorageBackend.SameSubvolumeRoot(
            rootStat, rootSubvolumeId, sameFilesystemIdentity, otherSubvolumeId));
        Assert.True(BtrfsStorageBackend.SameSubvolumeRoot(
            rootStat, rootSubvolumeId, sameFilesystemIdentity, rootSubvolumeId));

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        var view = await test.Store.Snapshots.ViewAsync(SnapshotKey.Create("pin-check-view"), key, test.Lease).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        using var mount = view.OpenPinnedMountPlan();
        var otherView = await test.Store.Snapshots.ViewAsync(
            SnapshotKey.Create("pin-check-other-view"), otherKey, test.Lease).ConfigureAwait(false);
        await using var otherViewScope = otherView.ConfigureAwait(false);
        using var otherMount = otherView.OpenPinnedMountPlan();
        reader.VerifyPinnedRoots();
        reader.VerifyPinnedRoots(mount);
        Assert.Equal(StorageErrorCodes.LayerRejected,
            Assert.Throws<StorageException>(() => reader.VerifyPinnedRoots(otherMount)).Code);

        var snapshots = test.Store.Layout.Snapshots;
        using var otherDirectory = Fs.OpenDirectory(test.Store.Layout.Snapshots, otherId);
        var originalWritable = false;
        var otherWritable = false;
        try
        {
            BtrfsInterop.SetReadOnly(root, false);
            originalWritable = true;
            BtrfsInterop.SetReadOnly(otherRoot, false);
            otherWritable = true;
            Fs.Rename(snapshots, id, snapshots, "pin-check-original", 0);
            Fs.Mkdir(snapshots, id, 0x1C0);
            using var replacement = Fs.OpenDirectory(snapshots, id);
            try
            {
                Fs.Rename(otherDirectory, StorageBackend.DataName, replacement, StorageBackend.DataName, 0);
                try
                {
                    Assert.Equal(StorageErrorCodes.LayerRejected,
                        Assert.Throws<StorageException>(() => reader.VerifyPinnedRoots()).Code);
                    Assert.Equal(StorageErrorCodes.LayerRejected,
                        Assert.Throws<StorageException>(() => reader.VerifyPinnedRoots(otherMount)).Code);
                    Assert.Equal("content"u8.ToArray(), reader.ReadFile("file", 7));
                }
                finally
                {
                    Fs.Rename(replacement, StorageBackend.DataName, otherDirectory, StorageBackend.DataName, 0);
                }
            }
            finally
            {
                _ = Fs.TryUnlink(snapshots, id, isDirectory: true);
                Fs.Rename(snapshots, "pin-check-original", snapshots, id, 0);
            }
        }
        finally
        {
            if (originalWritable)
            {
                BtrfsInterop.SetReadOnly(root, true);
            }

            if (otherWritable)
            {
                BtrfsInterop.SetReadOnly(otherRoot, true);
            }
        }

        reader.VerifyPinnedRoots(mount);
        Assert.Equal("content"u8.ToArray(), reader.ReadFile("file", 7));

        async Task<string> CommitAsync(string activeKey, SnapshotKey committedKey, string content)
        {
            var active = await test.Store.Snapshots.PrepareAsync(
                SnapshotKey.Create(activeKey), null, null, test.Lease).ConfigureAwait(false);
            await using (active.ConfigureAwait(false))
            {
                using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
                {
                    await SnapshotStoreTests.WriteAsync(writer, "file", content).ConfigureAwait(false);
                    writer.Complete();
                }

                _ = await active.CommitAsync(committedKey).ConfigureAwait(false);
                return active.Id;
            }
        }
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-021")]
    public void Contained_reader_rejects_crossing_a_mount()
    {
        using var fileSystem = LoopbackFileSystem.Create("ext4", ["mkfs.ext4", "-q"], "");
        var file = Path.Combine(fileSystem.MountPoint, "file");
        File.WriteAllText(file, "inside mount");
        using var root = Fs.OpenRootDirectory(fileSystem.Directory);

        Assert.Equal(StorageErrorCodes.IoFailed,
            Assert.Throws<StorageException>(() => ContainedTreeReader.Stat(root, "mnt")).Code);
        Assert.Equal(StorageErrorCodes.IoFailed,
            Assert.Throws<StorageException>(() => ContainedTreeReader.ReadFile(root, "mnt/file", 100)).Code);
        Assert.Equal(StorageErrorCodes.IoFailed,
            Assert.Throws<StorageException>(() => ContainedTreeReader.List(root, "mnt", 100)).Code);
        Assert.Equal("inside mount", File.ReadAllText(file));
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-008")]
    public async Task Btrfs_commits_are_read_only_subvolumes_and_quotas_are_enforced()
    {
        using var fileSystem = LoopbackFileSystem.Create("btrfs", ["mkfs.btrfs", "-q"], "");
        _ = Run("btrfs", "quota", "enable", fileSystem.MountPoint);
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Btrfs).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        Assert.Equal(StorageBackendKind.Btrfs, test.Store.Backend.Kind);
        Assert.True(test.Store.Backend.Capabilities.HasFlag(StorageCapabilities.Quota));

        var image = await UnpackTwoLayersAsync(test).ConfigureAwait(false);
        var info = await test.Store.Snapshots.StatAsync(image.SnapshotKey).ConfigureAwait(false);
        Assert.NotNull(info);
        var committedData = SnapshotDataPath(test, image.SnapshotKey);
        _ = Assert.ThrowsAny<IOException>(() => File.WriteAllText(Path.Combine(committedData, "etc", "new"), "x"));

        var container = await new OciLayerStore(test.Store)
            .CreateContainerAsync(SnapshotKey.Create("quota"), image.ChainId, new PrepareOptions { QuotaBytes = QuotaBytes }, test.Lease).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var target = Directory.CreateDirectory(Path.Combine(fileSystem.Directory, "rootfs")).FullName;
        var mounted = await container.MountAsync(target).ConfigureAwait(false);
        await using (mounted.ConfigureAwait(false))
        {
            Assert.Equal("top", await File.ReadAllTextAsync(Path.Combine(target, "etc", "a")).ConfigureAwait(false));
            Assert.False(File.Exists(Path.Combine(target, "etc", "b")));
            AssertQuotaExceeded(Path.Combine(target, "big"));
        }

        Assert.Equal(QuotaBytes, (await container.GetUsageAsync().ConfigureAwait(false)).QuotaBytes);
    }

    [Theory(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-003")]
    [InlineData((int)SnapshotStore.CommitPhase.BeforeMetadataWrite)]
    [InlineData((int)SnapshotStore.CommitPhase.BeforeActiveSync)]
    public async Task Failed_btrfs_commit_restores_a_released_active_snapshot_to_writable_state(int failurePhase)
    {
        using var fileSystem = LoopbackFileSystem.Create("btrfs", ["mkfs.btrfs", "-q"], "");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Btrfs).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var activeKey = SnapshotKey.Create("active");
        var committedKey = SnapshotKey.Create("committed");
        var original = await test.Store.Snapshots.PrepareAsync(activeKey, null, null, test.Lease).ConfigureAwait(false);
        original.Release();
        await original.DisposeAsync().ConfigureAwait(false);
        var reopened = await test.Store.Snapshots.OpenActiveAsync(activeKey, test.Lease).ConfigureAwait(false);
        test.Store.Snapshots.CommitTestHook = phase =>
        {
            if ((int)phase == failurePhase)
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "injected directory sync failure");
            }
        };

        _ = await Assert.ThrowsAsync<StorageException>(async () =>
            await reopened.CommitAsync(committedKey).ConfigureAwait(false)).ConfigureAwait(false);
        test.Store.Snapshots.CommitTestHook = null;
        await reopened.DisposeAsync().ConfigureAwait(false);

        var retained = await test.Store.Snapshots.OpenActiveAsync(activeKey, test.Lease).ConfigureAwait(false);
        await using (retained.ConfigureAwait(false))
        {
            using (var writer = retained.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("restored", SnapshotStoreTests.Directory);
                writer.Complete();
            }

            _ = await retained.CommitAsync(committedKey).ConfigureAwait(false);
        }

        Assert.NotNull(await test.Store.Snapshots.StatAsync(committedKey).ConfigureAwait(false));
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-003")]
    public async Task Btrfs_commit_key_collision_keeps_released_active_snapshot_writable()
    {
        using var fileSystem = LoopbackFileSystem.Create("btrfs", ["mkfs.btrfs", "-q"], "");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Btrfs).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var occupied = SnapshotKey.Create("occupied");
        var first = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("first"), null, null, test.Lease).ConfigureAwait(false);
        await using (first.ConfigureAwait(false))
        {
            _ = await first.CommitAsync(occupied).ConfigureAwait(false);
        }

        var activeKey = SnapshotKey.Create("active");
        var original = await test.Store.Snapshots.PrepareAsync(activeKey, null, null, test.Lease).ConfigureAwait(false);
        original.Release();
        await original.DisposeAsync().ConfigureAwait(false);
        var reopened = await test.Store.Snapshots.OpenActiveAsync(activeKey, test.Lease).ConfigureAwait(false);
        var failure = await Assert.ThrowsAsync<StorageException>(async () =>
            await reopened.CommitAsync(occupied).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.AlreadyExists, failure.Code);
        await reopened.DisposeAsync().ConfigureAwait(false);

        var retained = await test.Store.Snapshots.OpenActiveAsync(activeKey, test.Lease).ConfigureAwait(false);
        await using (retained.ConfigureAwait(false))
        {
            using (var writer = retained.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("restored", SnapshotStoreTests.Directory);
                writer.Complete();
            }

            _ = await retained.CommitAsync(SnapshotKey.Create("replacement")).ConfigureAwait(false);
        }
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-015")]
    public async Task Overlay_on_ext4_enforces_project_quotas()
    {
        using var fileSystem = LoopbackFileSystem.Create("ext4", ["mkfs.ext4", "-q", "-O", "project,quota"], "prjquota");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        Assert.True(test.Store.Backend.Capabilities.HasFlag(StorageCapabilities.Quota));
        var image = await UnpackTwoLayersAsync(test).ConfigureAwait(false);

        var container = await new OciLayerStore(test.Store)
            .CreateContainerAsync(SnapshotKey.Create("quota"), image.ChainId, new PrepareOptions { QuotaBytes = QuotaBytes }, test.Lease).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var target = Directory.CreateDirectory(Path.Combine(fileSystem.Directory, "rootfs")).FullName;
        var mounted = await container.MountAsync(target).ConfigureAwait(false);
        await using (mounted.ConfigureAwait(false))
        {
            Assert.Equal("top", await File.ReadAllTextAsync(Path.Combine(target, "etc", "a")).ConfigureAwait(false));
            AssertQuotaExceeded(Path.Combine(target, "big"));
        }

        var usage = await container.GetUsageAsync().ConfigureAwait(false);
        Assert.Equal(QuotaBytes, usage.QuotaBytes);
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-023")]
    public async Task Overlay_reader_agrees_with_a_real_mounted_image_on_visible_entries()
    {
        using var fileSystem = LoopbackFileSystem.Create("ext4", ["mkfs.ext4", "-q"], "");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var image = await UnpackTwoLayersAsync(test).ConfigureAwait(false);
        var view = await test.Store.Snapshots.ViewAsync(SnapshotKey.Create("reader-view"), image.SnapshotKey, test.Lease).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        var target = Directory.CreateDirectory(Path.Combine(fileSystem.Directory, "reader-rootfs")).FullName;
        var mounted = await view.MountAsync(target).ConfigureAwait(false);
        await using var mountedScope = mounted.ConfigureAwait(false);
        var reader = await test.Store.Snapshots.OpenReaderAsync(image.SnapshotKey).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);

        Assert.Equal("top", await File.ReadAllTextAsync(Path.Combine(target, "etc", "a")).ConfigureAwait(false));
        Assert.Equal("top"u8.ToArray(), reader.ReadFile("etc/a", 3));
        Assert.False(File.Exists(Path.Combine(target, "etc", "b")));
        Assert.Null(reader.Stat("etc/b"));
        Assert.Collection(reader.List("etc", 1), name => Assert.Equal("a", name));
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-009")]
    public async Task Reflink_on_xfs_clones_without_copy_fallback_and_enforces_project_quotas()
    {
        using var fileSystem = LoopbackFileSystem.Create("xfs", ["mkfs.xfs", "-q", "-m", "reflink=1"], "prjquota");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Reflink, static options => options with { AllowCopyFallback = false }).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        Assert.Equal(StorageBackendKind.Reflink, test.Store.Backend.Kind);
        Assert.True(test.Store.Backend.Capabilities.HasFlag(StorageCapabilities.Reflink));
        Assert.True(test.Store.Backend.Capabilities.HasFlag(StorageCapabilities.Quota));
        var image = await UnpackTwoLayersAsync(test).ConfigureAwait(false);

        var container = await new OciLayerStore(test.Store)
            .CreateContainerAsync(SnapshotKey.Create("quota"), image.ChainId, new PrepareOptions { QuotaBytes = QuotaBytes }, test.Lease).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var target = Directory.CreateDirectory(Path.Combine(fileSystem.Directory, "rootfs")).FullName;
        var mounted = await container.MountAsync(target).ConfigureAwait(false);
        await using (mounted.ConfigureAwait(false))
        {
            Assert.Equal("top", await File.ReadAllTextAsync(Path.Combine(target, "etc", "a")).ConfigureAwait(false));
            Assert.False(File.Exists(Path.Combine(target, "etc", "b")));
            AssertQuotaExceeded(Path.Combine(target, "big"));
        }

        Assert.Equal(QuotaBytes, (await container.GetUsageAsync().ConfigureAwait(false)).QuotaBytes);
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-015")]
    public async Task Quota_requests_fail_closed_on_ext4_without_project_quota()
    {
        using var fileSystem = LoopbackFileSystem.Create("ext4", ["mkfs.ext4", "-q"], "");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        Assert.False(test.Store.Backend.Capabilities.HasFlag(StorageCapabilities.Quota));

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("quota"), null, new PrepareOptions { QuotaBytes = QuotaBytes }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.QuotaUnavailable, error.Code);
    }

    [Theory(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-011")]
    [InlineData(StorageBackendKind.Overlay)]
    [InlineData(StorageBackendKind.Reflink)]
    public async Task Full_oci_unpack_preserves_ownership_devices_and_whiteouts_in_a_mounted_rootfs(StorageBackendKind backend)
    {
        var mkfs = backend == StorageBackendKind.Reflink ? new[] { "mkfs.btrfs", "-q" } : ["mkfs.ext4", "-q"];
        using var fileSystem = LoopbackFileSystem.Create(backend == StorageBackendKind.Reflink ? "btrfs" : "ext4", mkfs, "");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var bottom = await new LayerBuilder()
            .Directory("etc").File("etc/owned", "o", 0x1A4, 1234).File("etc/gone", "g")
            .Directory("dev").Node("dev/null", TarEntryKind.CharacterDevice, 1, 3)
            .BuildAsync().ConfigureAwait(false);
        var top = await new LayerBuilder().Whiteout("etc/gone").BuildAsync(OciCompression.Zstd).ConfigureAwait(false);
        await OciLayerStoreTests.IngestAsync(test, bottom, top).ConfigureAwait(false);
        var image = await layers.UnpackAsync([bottom.Descriptor, top.Descriptor], new OciUnpackOptions { Policy = OciUnpackPolicy.FullOci }, test.Lease).ConfigureAwait(false);

        var view = await test.Store.Snapshots.ViewAsync(SnapshotKey.Create("view"), image.SnapshotKey, test.Lease).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        var target = Directory.CreateDirectory(Path.Combine(fileSystem.Directory, "rootfs")).FullName;
        var mounted = await view.MountAsync(target).ConfigureAwait(false);
        await using (mounted.ConfigureAwait(false))
        {
            Assert.Equal("1234", Run("stat", "-c", "%u", Path.Combine(target, "etc", "owned")).Trim());
            Assert.Equal("character special file 1:3", Run("stat", "-c", "%F %Hr:%Lr", Path.Combine(target, "dev", "null")).Trim());
            Assert.False(File.Exists(Path.Combine(target, "etc", "gone")));
            _ = Assert.ThrowsAny<IOException>(() => File.WriteAllText(Path.Combine(target, "etc", "new"), "x"));
        }
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-008")]
    public async Task Btrfs_satisfies_the_shared_diff_commit_and_export_contracts()
    {
        using var fileSystem = LoopbackFileSystem.Create("btrfs", ["mkfs.btrfs", "-q"], "");

        await WithBtrfsStoreAsync(fileSystem, "diff", SnapshotStoreTests.AssertChildChangesAsync).ConfigureAwait(false);
        await WithBtrfsStoreAsync(fileSystem, "export", OciLayerStoreTests.AssertExportDiffAsync).ConfigureAwait(false);
        await WithBtrfsStoreAsync(fileSystem, "commit", test => OciLayerStoreTests.AssertCommitRoundTripAsync(
            test, () => TestStore.CreateAsync(Subdirectory(fileSystem, "commit-fresh"), StorageBackendKind.Btrfs), OciCompression.Zstd)).ConfigureAwait(false);
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-006")]
    public async Task Btrfs_advisory_immutability_leaves_committed_subvolumes_writable()
    {
        using var fileSystem = LoopbackFileSystem.Create("btrfs", ["mkfs.btrfs", "-q"], "");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Btrfs, static options => options with { Immutability = LayerImmutability.Advisory }).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        Assert.False(test.Store.Backend.Capabilities.HasFlag(StorageCapabilities.EnforcedImmutability));

        var image = await UnpackTwoLayersAsync(test).ConfigureAwait(false);
        var written = Path.Combine(SnapshotDataPath(test, image.SnapshotKey), "etc", "new");
        await File.WriteAllTextAsync(written, "x").ConfigureAwait(false);

        Assert.Equal("false", Run("btrfs", "property", "get", "-ts", SnapshotDataPath(test, image.SnapshotKey), "ro").Trim().Split('=')[1]);
    }

    [Theory(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-004")]
    [InlineData("btrfs", StorageBackendKind.Btrfs)]
    [InlineData("xfs", StorageBackendKind.Reflink)]
    [InlineData("ext4", StorageBackendKind.Overlay)]
    public async Task Auto_selects_the_preferred_backend_for_the_underlying_filesystem(string type, StorageBackendKind expected)
    {
        string[] mkfs = type switch
        {
            "btrfs" => ["mkfs.btrfs", "-q"],
            "xfs" => ["mkfs.xfs", "-q", "-m", "reflink=1"],
            _ => ["mkfs.ext4", "-q"],
        };
        using var fileSystem = LoopbackFileSystem.Create(type, mkfs, "");

        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Auto, static options => options with { AllowCopyFallback = false }).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);

        Assert.Equal(expected, test.Store.Backend.Kind);
        var image = await UnpackTwoLayersAsync(test).ConfigureAwait(false);
        Assert.Equal("top", (await OciLayerStoreTests.FlattenAsync(test, image.SnapshotKey).ConfigureAwait(false))["etc/a"]);
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-010")]
    public async Task Id_shifted_unpack_writes_host_ids_and_rejects_ids_outside_the_range()
    {
        using var fileSystem = LoopbackFileSystem.Create("ext4", ["mkfs.ext4", "-q"], "");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var policy = OciUnpackPolicy.FullOci with { IdShift = new OciIdShift(100_000, 65_536) };
        var inRange = await new LayerBuilder().Directory("etc").File("etc/owned", "o", 0x1A4, 1234).BuildAsync().ConfigureAwait(false);
        var outside = await new LayerBuilder().File("far", "f", 0x1A4, 70_000).BuildAsync().ConfigureAwait(false);
        await OciLayerStoreTests.IngestAsync(test, inRange, outside).ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);

        var image = await layers.UnpackAsync([inRange.Descriptor], new OciUnpackOptions { Policy = policy }, test.Lease).ConfigureAwait(false);
        var data = SnapshotDataPath(test, image.SnapshotKey);
        Assert.Equal("101234:101234", Run("stat", "-c", "%u:%g", Path.Combine(data, "etc", "owned")).Trim());
        Assert.Equal("100000:100000", Run("stat", "-c", "%u:%g", Path.Combine(data, "etc")).Trim());

        var error = await Assert.ThrowsAsync<StorageException>(async () =>
            await layers.UnpackAsync([outside.Descriptor], new OciUnpackOptions { Policy = policy }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(StorageErrorCodes.LayerRejected, error.Code);
    }

    [Fact(Requires = StorageTestLane.Privileged)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-007")]
    public async Task Overlay_mounts_the_deepest_accepted_chain()
    {
        using var fileSystem = LoopbackFileSystem.Create("ext4", ["mkfs.ext4", "-q"], "");
        var test = await TestStore.CreateAsync(fileSystem.MountPoint, StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var (deepest, _) = await SnapshotStoreTests.BuildMaximumChainAsync(test).ConfigureAwait(false);
        var maximum = test.Store.Backend.MaximumChainDepth;

        var container = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("deepest"), deepest, null, test.Lease).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var target = Directory.CreateDirectory(Path.Combine(fileSystem.Directory, "rootfs")).FullName;
        var mounted = await container.MountAsync(target).ConfigureAwait(false);
        await using (mounted.ConfigureAwait(false))
        {
            Assert.Equal("0", await File.ReadAllTextAsync(Path.Combine(target, "layer0")).ConfigureAwait(false));
            var last = (maximum - 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(last, await File.ReadAllTextAsync(Path.Combine(target, "layer" + last)).ConfigureAwait(false));
            await File.WriteAllTextAsync(Path.Combine(target, "upper"), "u").ConfigureAwait(false);
        }
    }

    private static async Task WithBtrfsStoreAsync(LoopbackFileSystem fileSystem, string name, Func<TestStore, Task> contract)
    {
        var test = await TestStore.CreateAsync(Subdirectory(fileSystem, name), StorageBackendKind.Btrfs).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        Assert.Equal(StorageBackendKind.Btrfs, test.Store.Backend.Kind);
        await contract(test).ConfigureAwait(false);
    }

    private static string Subdirectory(LoopbackFileSystem fileSystem, string name) =>
        Directory.CreateDirectory(Path.Combine(fileSystem.MountPoint, name)).FullName;

    private static async Task<UnpackedImage> UnpackTwoLayersAsync(TestStore test)
    {
        var bottom = await new LayerBuilder().Directory("etc").File("etc/a", "bottom").File("etc/b", "b").BuildAsync().ConfigureAwait(false);
        var top = await new LayerBuilder().Directory("etc").File("etc/a", "top").Whiteout("etc/b").BuildAsync(OciCompression.Zstd).ConfigureAwait(false);
        await OciLayerStoreTests.IngestAsync(test, bottom, top).ConfigureAwait(false);
        return await new OciLayerStore(test.Store).UnpackAsync([bottom.Descriptor, top.Descriptor], new OciUnpackOptions { Policy = OciUnpackPolicy.FullOci }, test.Lease).ConfigureAwait(false);
    }

    private static string SnapshotDataPath(TestStore test, SnapshotKey key)
    {
        var link = Path.Combine(test.Directory, "store", "names", "committed", key.Encode());
        var target = new FileInfo(link).ResolveLinkTarget(returnFinalTarget: false)?.FullName ?? throw new InvalidOperationException("committed name is not a link");
        return Path.Combine(target, StorageBackend.DataName);
    }

    private static void AssertQuotaExceeded(string path)
    {
        var chunk = new byte[64 * 1024];
        var error = Assert.ThrowsAny<IOException>(() =>
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0);
            for (var written = 0L; written < QuotaBytes * 8; written += chunk.Length)
            {
                stream.Write(chunk);
                stream.Flush(flushToDisk: true);
            }
        });
        Assert.NotNull(error);
    }

    private static string Run(string fileName, params string[] arguments)
    {
        var start = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{fileName} did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new InvalidOperationException($"{fileName} {string.Join(' ', arguments)} exited {process.ExitCode}: {error}");
    }

    /// <summary>A sparse image file formatted and loop-mounted under a private test directory.</summary>
    private sealed class LoopbackFileSystem : IDisposable
    {
        private LoopbackFileSystem(string directory)
        {
            Directory = directory;
        }

        public string Directory { get; }

        public string MountPoint => Path.Combine(Directory, "mnt");

        public static LoopbackFileSystem Create(string type, string[] mkfs, string options)
        {
            var result = new LoopbackFileSystem(TestStore.CreateDirectory());
            try
            {
                var image = Path.Combine(result.Directory, "image");
                using (var file = File.Create(image))
                {
                    file.SetLength(ImageBytes);
                }

                _ = Run(mkfs[0], [.. mkfs[1..], image]);
                _ = System.IO.Directory.CreateDirectory(result.MountPoint);
                _ = Run("mount", "-t", type, "-o", options.Length == 0 ? "loop" : "loop," + options, image, result.MountPoint);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            foreach (var mount in File.ReadAllLines("/proc/self/mounts").Select(static line => line.Split(' ')[1]).Where(point => point.StartsWith(Directory, StringComparison.Ordinal)).Reverse())
            {
                try
                {
                    _ = Run("umount", "-l", mount);
                }
                catch (InvalidOperationException)
                {
                }
            }

            TestStore.RemoveTree(Directory);
        }
    }
}
