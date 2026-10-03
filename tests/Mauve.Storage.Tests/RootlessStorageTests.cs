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
    private static readonly string LauncherPath = typeof(RootlessStorageTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == "SandboxLauncherPath").Value!;

    [FeatureFact("FEAT-21", "FEAT-21-016", Requires = StorageTestLane.Rootless)]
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
    }
}
