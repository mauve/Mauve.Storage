using Mauve.Sandbox;

namespace Mauve.Storage.Tests;

/// <summary>Mount plan contents and immutability capability reporting.</summary>
[TestClass]
public sealed class MountPlanTests
{
    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-017 Mount plans and convenience mounts")]
    public async Task Overlay_container_plans_default_to_nosuid_and_nodev()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = await CommitParentAsync(test).ConfigureAwait(false);

        var container = await test.Store.Snapshots.PrepareAsync(SnapshotKey.Create("test/container"), parent, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var containerScope = container.ConfigureAwait(false);
        var plan = container.GetMountPlan();

        Assert.AreEqual(MountPlanKind.FileSystem, plan.Kind);
        Assert.AreEqual("overlay", plan.FileSystemType);
        Assert.IsTrue(plan.NoSetUid);
        Assert.IsTrue(plan.NoDevices);
        Assert.IsFalse(plan.ReadOnly);
        Assert.IsFalse(plan.NoExecute);
        Assert.AreEqual(SandboxMountOptions.NoSetUid | SandboxMountOptions.NoDevices, plan.SandboxOptions);
        Assert.Contains(parameter => parameter.Key == "upperdir", plan.Parameters);
        Assert.Contains(parameter => parameter.Key == "workdir", plan.Parameters);
        Assert.Contains(parameter => parameter is { Key: "redirect_dir", Value: "nofollow" }, plan.Parameters);
        Assert.HasCount(plan.Parameters.Count, plan.SandboxParameters);
        _ = plan.ToSandboxMount("/mnt/root");
        _ = plan.ApplyTo(SandboxBuilder.Create("/bin/true", "/bin/true"));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-017 Mount plans and convenience mounts")]
    [DataRow(StorageBackendKind.Reflink)]
    [DataRow(StorageBackendKind.Overlay)]
    public async Task View_plans_are_read_only_and_options_are_honoured(StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parent = await CommitParentAsync(test).ConfigureAwait(false);

        var view = await test.Store.Snapshots.ViewAsync(SnapshotKey.Create("test/view"), parent, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        var plan = view.GetMountPlan(new MountPlanOptions { ReadOnly = false, NoExecute = true, NoDevices = false });

        Assert.IsTrue(plan.ReadOnly);
        Assert.IsTrue(plan.NoExecute);
        Assert.IsTrue(plan.NoSetUid);
        Assert.IsFalse(plan.NoDevices);
        Assert.IsTrue(plan.SandboxOptions.HasFlag(SandboxMountOptions.ReadOnly));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-006 Layer immutability")]
    [DataRow(StorageBackendKind.Reflink, LayerImmutability.Enforced, true)]
    [DataRow(StorageBackendKind.Reflink, LayerImmutability.Advisory, false)]
    [DataRow(StorageBackendKind.Overlay, LayerImmutability.Enforced, true)]
    [DataRow(StorageBackendKind.Overlay, LayerImmutability.Advisory, false)]
    public async Task Immutability_mode_is_reported_as_a_capability(StorageBackendKind backend, LayerImmutability immutability, bool enforced)
    {
        var test = await TestStore.CreateAsync(backend, options => options with { Immutability = immutability }).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);

        Assert.AreEqual(enforced, test.Store.Backend.Capabilities.HasFlag(StorageCapabilities.EnforcedImmutability));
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

    public TestContext TestContext { get; set; } = null!;
}
