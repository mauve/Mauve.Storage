using System.Reflection;
using System.Security.Cryptography;
using Mauve.Sandbox;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

/// <summary>
/// Rootless-lane evidence (<c>MAUVE_STORAGE_ROOTLESS_TESTS=1</c> as a non-root user with unprivileged user
/// namespaces): a rootless store squashes foreign ownership only when asked, and its overlay mount plan
/// is applied by the real <c>mauve-sandbox-launcher</c> as the sandbox root filesystem.
/// </summary>
public sealed class RootlessStorageTests
{
    private static readonly string LauncherPath = Path.Join(
        AppContext.BaseDirectory,
        "runtimes",
        typeof(RootlessStorageTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "SandboxLauncherArchitecture").Value,
        "native",
        "mauve-sandbox-launcher");

    [Fact(Requires = StorageTestLane.Mapped)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-024")]
    public async Task Pinned_committed_overlay_view_is_mounted_read_only_in_a_mapped_sandbox()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var bottom = await new LayerBuilder().Directory("etc").File("etc/a", "bottom")
            .File("etc/b", "hidden").BuildAsync().ConfigureAwait(false);
        var top = await new LayerBuilder().Directory("etc").File("etc/a", "top")
            .Whiteout("etc/b").BuildAsync().ConfigureAwait(false);
        await OciLayerStoreTests.IngestAsync(test, bottom, top).ConfigureAwait(false);
        var image = await layers.UnpackAsync([bottom.Descriptor, top.Descriptor],
            new OciUnpackOptions { Policy = OciUnpackPolicy.FullOciRootless }, test.Lease).ConfigureAwait(false);
        var view = await test.Store.Snapshots.ViewAsync(
            SnapshotKey.Create("pinned/actual-view"), image.SnapshotKey, test.Lease).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        using var pinned = view.OpenPinnedMountPlan(new MountPlanOptions { NoExecute = true });

        var root = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pinned/actual-root"), null, null, test.Lease).ConfigureAwait(false);
        await using var rootScope = root.ConfigureAwait(false);
        using (var writer = root.OpenWriter(SnapshotStoreTests.WriterOptions))
        {
            writer.CreateDirectory("usr", SnapshotStoreTests.Directory);
            writer.CreateDirectory("workspace", SnapshotStoreTests.Directory);
            writer.CreateSymlink("bin", "usr/bin", SnapshotStoreTests.Directory);
            writer.CreateSymlink("lib", "usr/lib", SnapshotStoreTests.Directory);
            writer.CreateSymlink("lib64", "usr/lib64", SnapshotStoreTests.Directory);
            writer.Complete();
        }

        var builder = SandboxBuilder.Create("/bin/sh", "/bin/sh", "-c",
            "test \"$(cat /workspace/etc/a)\" = top && test ! -e /workspace/etc/b && ! echo changed > /workspace/etc/a")
            .WithPrivilege(SandboxPrivilege.Root)
            .MapUserIds(0, 0).MapUserIds(1, 1, 65535)
            .MapGroupIds(0, 0).MapGroupIds(1, 1, 65535)
            .WithIdentity(0, 0, allowRoot: true)
            .AddMount(SandboxMount.Bind("/usr", "/usr", SandboxMountOptions.ReadOnly |
                SandboxMountOptions.NoSetUid | SandboxMountOptions.NoDevices | SandboxMountOptions.Recursive))
            .AddMount(pinned.ToSandboxMount("/workspace"))
            .WithSeccomp(SeccompPolicy.AllowAll);
        var spec = root.GetMountPlan().ApplyTo(builder).Build();
        using var launcher = File.OpenRead(LauncherPath);
        var sandbox = await new SandboxLauncher(LauncherPath, await SHA256.HashDataAsync(launcher).ConfigureAwait(false))
            .StartAsync(spec).ConfigureAwait(false);
        await using var sandboxScope = sandbox.ConfigureAwait(false);
        Assert.Equal(0, (await sandbox.WaitForExitAsync().ConfigureAwait(false)).ExitCode);
        var reader = await test.Store.Snapshots.OpenReaderAsync(image.SnapshotKey).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        Assert.Equal("top"u8.ToArray(), reader.ReadFile("etc/a", 3));
    }

    [Fact(Requires = StorageTestLane.Mapped)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-031")]
    public async Task Pinned_full_tree_entries_mount_without_exposing_siblings()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("entry-pins/source");
        var source = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("entry-pins/active"), null, null, test.Lease).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            using (var writer = source.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("dir", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "dir/a", "directory").ConfigureAwait(false);
                await SnapshotStoreTests.WriteAsync(writer, "file", "selected").ConfigureAwait(false);
                await SnapshotStoreTests.WriteAsync(writer, "hidden", "secret").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await source.CommitAsync(key).ConfigureAwait(false);
        }

        var reader = await test.Store.Snapshots.OpenReaderAsync(key).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        using var file = reader.OpenFileHandleNoLinks("file");
        using var directory = reader.OpenDirectoryHandleNoLinks("dir");
        var root = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("entry-pins/root"), null, null, test.Lease).ConfigureAwait(false);
        await using var rootScope = root.ConfigureAwait(false);
        using (var writer = root.OpenWriter(SnapshotStoreTests.WriterOptions))
        {
            writer.CreateDirectory("usr", SnapshotStoreTests.Directory);
            writer.CreateDirectory("workspace", SnapshotStoreTests.Directory);
            writer.CreateSymlink("bin", "usr/bin", SnapshotStoreTests.Directory);
            writer.CreateSymlink("lib", "usr/lib", SnapshotStoreTests.Directory);
            writer.CreateSymlink("lib64", "usr/lib64", SnapshotStoreTests.Directory);
            writer.Complete();
        }

        var builder = SandboxBuilder.Create("/bin/sh", "/bin/sh", "-c",
            "test \"$(cat /workspace/file)\" = selected && test \"$(cat /workspace/dir/a)\" = directory && " +
            "test ! -e /workspace/hidden && ! echo changed > /workspace/file && ! echo changed > /workspace/dir/a")
            .WithPrivilege(SandboxPrivilege.Root)
            .MapUserIds(0, 0).MapUserIds(1, 1, 65535)
            .MapGroupIds(0, 0).MapGroupIds(1, 1, 65535)
            .WithIdentity(0, 0, allowRoot: true)
            .AddMount(SandboxMount.Bind("/usr", "/usr", SandboxMountOptions.ReadOnly |
                SandboxMountOptions.NoSetUid | SandboxMountOptions.NoDevices | SandboxMountOptions.Recursive))
            .AddMount(SandboxMount.BindFileHandle(file, "/workspace/file"))
            .AddMount(SandboxMount.BindDirectoryHandle(directory, "/workspace/dir"))
            .WithSeccomp(SeccompPolicy.AllowAll);
        var spec = root.GetMountPlan().ApplyTo(builder).Build();
        using var launcher = File.OpenRead(LauncherPath);
        var sandbox = await new SandboxLauncher(LauncherPath, await SHA256.HashDataAsync(launcher).ConfigureAwait(false))
            .StartAsync(spec).ConfigureAwait(false);
        await using var sandboxScope = sandbox.ConfigureAwait(false);
        Assert.Equal(0, (await sandbox.WaitForExitAsync().ConfigureAwait(false)).ExitCode);
        Assert.Equal("selected"u8.ToArray(), reader.ReadFile("file", 8));
    }

    [Fact(Requires = StorageTestLane.Rootless)]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-016")]
    public async Task A_rootless_overlay_container_runs_in_a_rootless_sandbox_and_commits_its_changes()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var layers = new OciLayerStore(test.Store);
        var bottom = await new LayerBuilder()
            .Directory("usr").Directory("etc").Directory("proc").Directory("tmp")
            .Symlink("bin", "usr/bin").Symlink("lib", "usr/lib").Symlink("lib64", "usr/lib64")
            .File("etc/a", "bottom", 0x1A4, 1234).File("etc/b", "b")
            .BuildAsync().ConfigureAwait(false);
        var top = await new LayerBuilder().Directory("etc").File("etc/a", "top").Whiteout("etc/b").BuildAsync(OciCompression.Zstd).ConfigureAwait(false);
        await OciLayerStoreTests.IngestAsync(test, bottom, top).ConfigureAwait(false);

        var rejected = await Assert.ThrowsAsync<StorageException>(async () =>
            await layers.UnpackAsync([bottom.Descriptor], new OciUnpackOptions { Policy = OciUnpackPolicy.FullOci }, test.Lease).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.NotEmpty(rejected.Code);
        var image = await layers.UnpackAsync([bottom.Descriptor, top.Descriptor], new OciUnpackOptions { Policy = OciUnpackPolicy.FullOciRootless }, test.Lease).ConfigureAwait(false);

        var container = await layers.CreateContainerAsync(SnapshotKey.Create("work"), image.ChainId, null, test.Lease).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var plan = container.GetMountPlan();
        Assert.Contains(plan.Parameters, parameter => parameter.Key == "userxattr");

        var builder = SandboxBuilder.Create("/bin/sh", "/bin/sh", "-c", "test \"$(cat /etc/a)\" = top && test ! -e /etc/b && echo new > /etc/new")
            .AddMount(SandboxMount.Bind("/usr", "/usr", SandboxMountOptions.ReadOnly | SandboxMountOptions.NoSetUid | SandboxMountOptions.NoDevices | SandboxMountOptions.Recursive))
            .AddMount(SandboxMount.Proc())
            .WithSeccomp(SeccompPolicy.AllowAll);
        var spec = plan.ApplyTo(builder).Build();
        int? exitCode;
        using (var stream = File.OpenRead(LauncherPath))
        {
            var sandbox = await new SandboxLauncher(LauncherPath, await SHA256.HashDataAsync(stream).ConfigureAwait(false)).StartAsync(spec).ConfigureAwait(false);
            await using (sandbox.ConfigureAwait(false))
            {
                exitCode = (await sandbox.WaitForExitAsync().ConfigureAwait(false)).ExitCode;
            }
        }

        Assert.Equal(0, exitCode);
        var result = await layers.CommitAsync(container, new OciCommitOptions { Compression = OciCompression.Gzip }, test.Lease).ConfigureAwait(false);
        Assert.False(result.Reused);
        var tree = await OciLayerStoreTests.FlattenAsync(test, result.ChainId.SnapshotKey).ConfigureAwait(false);
        Assert.Equal("new\n", tree["etc/new"]);
        Assert.Equal("top", tree["etc/a"]);
        Assert.False(tree.ContainsKey("etc/b"));
        using var diff = await test.Store.Snapshots.OpenDiffAsync(result.ChainId.SnapshotKey).ConfigureAwait(false);
        var metadata = Assert.Single(diff.EnumerateChanges(), change => change.Path == "etc/new").Metadata!;
        Assert.Equal(0U, metadata.UserId);
        Assert.Equal(0U, metadata.GroupId);
    }
}
