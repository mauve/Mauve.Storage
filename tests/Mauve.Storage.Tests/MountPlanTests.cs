using Mauve.Sandbox;

namespace Mauve.Storage.Tests;

/// <summary>Mount plan contents and immutability capability reporting.</summary>
public sealed class MountPlanTests
{
    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-017")]
    public async Task Overlay_container_plans_default_to_nosuid_and_nodev()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = await CommitParentAsync(test).ConfigureAwait(false);

        var container = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("test/container"), parent, null, test.Lease).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var plan = container.GetMountPlan();

        Assert.Equal(MountPlanKind.FileSystem, plan.Kind);
        Assert.Equal("overlay", plan.FileSystemType);
        Assert.True(plan.NoSetUid);
        Assert.True(plan.NoDevices);
        Assert.False(plan.ReadOnly);
        Assert.False(plan.NoExecute);
        Assert.Equal(SandboxMountOptions.NoSetUid | SandboxMountOptions.NoDevices, plan.SandboxOptions);
        Assert.Contains(plan.Parameters, parameter => parameter.Key == "upperdir");
        Assert.Contains(plan.Parameters, parameter => parameter.Key == "workdir");
        Assert.Contains(plan.Parameters, parameter => parameter is { Key: "redirect_dir", Value: "nofollow" });
        Assert.Equal(plan.Parameters.Count, plan.SandboxParameters.Count);
        _ = plan.ToSandboxMount("/mnt/root");
        _ = plan.ApplyTo(SandboxBuilder.Create("/bin/true", "/bin/true"));
    }

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-017")]
    [InlineData(StorageBackendKind.Reflink)]
    [InlineData(StorageBackendKind.Overlay)]
    public async Task View_plans_are_read_only_and_options_are_honoured(StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = await CommitParentAsync(test).ConfigureAwait(false);

        var view = await test.Store.Snapshots.ViewAsync(SnapshotKey.Create("test/view"), parent, test.Lease).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        var plan = view.GetMountPlan(new MountPlanOptions { ReadOnly = false, NoExecute = true, NoDevices = false });

        Assert.True(plan.ReadOnly);
        Assert.True(plan.NoExecute);
        Assert.True(plan.NoSetUid);
        Assert.False(plan.NoDevices);
        Assert.True(plan.SandboxOptions.HasFlag(SandboxMountOptions.ReadOnly));
    }

    [Theory]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-006")]
    [InlineData(StorageBackendKind.Reflink, LayerImmutability.Enforced, true)]
    [InlineData(StorageBackendKind.Reflink, LayerImmutability.Advisory, false)]
    [InlineData(StorageBackendKind.Overlay, LayerImmutability.Enforced, true)]
    [InlineData(StorageBackendKind.Overlay, LayerImmutability.Advisory, false)]
    public async Task Immutability_mode_is_reported_as_a_capability(StorageBackendKind backend, LayerImmutability immutability, bool enforced)
    {
        var test = await TestStore.CreateAsync(backend, options => options with { Immutability = immutability }).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);

        Assert.Equal(enforced, test.Store.Backend.Capabilities.HasFlag(StorageCapabilities.EnforcedImmutability));
    }

    private static async Task<SnapshotKey> CommitParentAsync(TestStore test)
    {
        var parent = SnapshotKey.Create("test/parent");
        var active = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("test/parent-build"), null, null, test.Lease).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            using (var writer = active.OpenWriter(SnapshotStoreTests.WriterOptions))
            {
                writer.CreateDirectory("etc", SnapshotStoreTests.Directory);
                await SnapshotStoreTests.WriteAsync(writer, "etc/a", "a").ConfigureAwait(false);
                writer.Complete();
            }

            _ = await active.CommitAsync(parent).ConfigureAwait(false);
        }

        return parent;
    }
}
