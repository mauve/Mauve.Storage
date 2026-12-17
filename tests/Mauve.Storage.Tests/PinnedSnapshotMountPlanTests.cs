using Mauve.Sandbox;

namespace Mauve.Storage.Tests;

[TestClass]
public sealed class PinnedSnapshotMountPlanTests
{
    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-024 Descriptor-pinned snapshot mount plans")]
    [DataRow(StorageBackendKind.Reflink)]
    [DataRow(StorageBackendKind.Overlay)]
    public async Task Committed_view_plan_is_read_only_and_disposable(StorageBackendKind backend)
    {
        var test = await TestStore.CreateAsync(backend).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("pinned/committed");
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pinned/active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (active.ConfigureAwait(false))
        {
            _ = await active.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var view = await test.Store.Snapshots.ViewAsync(
            SnapshotKey.Create("pinned/view"), key, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        var plan = view.OpenPinnedMountPlan(new MountPlanOptions { ReadOnly = false, NoExecute = true });
        Assert.AreEqual(MountPlanKind.Bind, plan.Plan.Kind);
        Assert.AreEqual(SandboxMountOptions.ReadOnly | SandboxMountOptions.NoSetUid |
            SandboxMountOptions.NoDevices | SandboxMountOptions.NoExecute, plan.Options);
        _ = plan.ToSandboxMount("/workspace");
        plan.Dispose();
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => plan.Options);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => plan.ToSandboxMount("/workspace"));
        await view.DisposeAsync().ConfigureAwait(false);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => view.OpenPinnedMountPlan());
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-024 Descriptor-pinned snapshot mount plans")]
    public async Task Committed_overlay_view_pins_ordered_lowers_and_rejects_malformed_plans()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var parentKey = SnapshotKey.Create("pinned/view-parent");
        var parent = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pinned/view-parent-active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (parent.ConfigureAwait(false))
        {
            _ = await parent.CommitAsync(parentKey, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var childKey = SnapshotKey.Create("pinned/view-child");
        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pinned/view-child-active"), parentKey, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (child.ConfigureAwait(false))
        {
            _ = await child.CommitAsync(childKey, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var view = await test.Store.Snapshots.ViewAsync(
            SnapshotKey.Create("pinned/overlay-view"), childKey, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var viewScope = view.ConfigureAwait(false);
        var chain = test.Store.Snapshots.BuildChain(view.Id, includeSelf: false);
        var plan = view.GetMountPlan(new MountPlanOptions { NoExecute = true });
        if (plan.Parameters.Any(parameter => parameter.Key == "lowerdir"))
        {
            Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
                () => view.OpenPinnedMountPlan()).Code);
            return;
        }

        using (var pinned = view.OpenPinnedMountPlan(new MountPlanOptions { ReadOnly = false, NoExecute = true }))
        {
            Assert.IsTrue(pinned.Plan.ReadOnly);
            Assert.IsTrue(pinned.Plan.NoExecute);
            _ = pinned.ToSandboxMount("/workspace");
        }

        KeyValuePair<string, string?>[][] variants =
        [
            [.. plan.Parameters.Skip(1)],
            [.. plan.Parameters.Reverse()],
            [.. plan.Parameters, new("upperdir", chain.Entries[0].DataPath)],
            [.. plan.Parameters, new("lowerdir+", "/other")],
        ];
        foreach (var parameters in variants)
        {
            var invalid = MountPlan.FileSystem("overlay", "overlay", parameters, new MountPlanOptions { ReadOnly = true });
            Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
                () => PinnedSnapshotMountPlan.Create(test.Store, chain, invalid, writable: false)).Code);
        }

        var writable = MountPlan.FileSystem("overlay", "overlay", plan.Parameters, MountPlanOptions.Default);
        Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
            () => PinnedSnapshotMountPlan.Create(test.Store, chain, writable, writable: false)).Code);
        var overLimit = new SnapshotChain([.. Enumerable.Repeat(chain.Entries[0], 61)]);
        Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
            () => PinnedSnapshotMountPlan.Create(test.Store, overLimit, plan, writable: false)).Code);
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-024 Descriptor-pinned snapshot mount plans")]
    public async Task Full_tree_plan_is_disposable_and_rejects_use_after_disposal()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pinned/full"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var activeScope = active.ConfigureAwait(false);
        var plan = active.OpenPinnedMountPlan(new MountPlanOptions { ReadOnly = true, NoExecute = true });
        Assert.AreEqual(MountPlanKind.Bind, plan.Plan.Kind);
        Assert.IsTrue(plan.Plan.ReadOnly);
        Assert.IsTrue(plan.Plan.NoExecute);
        _ = plan.ToSandboxMount("/workspace");
        plan.Dispose();
        plan.Dispose();
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => plan.Plan);
        _ = Assert.ThrowsExactly<ObjectDisposedException>(() => plan.ToSandboxMount("/workspace"));
    }

    [TestMethod]

    [TestProperty(Metadata.Requirement, "FEAT-21/FEAT-21-024 Descriptor-pinned snapshot mount plans")]
    public async Task Overlay_plan_rejects_incomplete_unsupported_or_changed_parameters()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("pinned/parent");
        var parent = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pinned/parent-active"), null, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using (parent.ConfigureAwait(false))
        {
            _ = await parent.CommitAsync(key, TestContext.CancellationToken).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pinned/child"), key, null, test.Lease, TestContext.CancellationToken).ConfigureAwait(false);
        await using var childScope = child.ConfigureAwait(false);
        var chain = test.Store.Snapshots.BuildChain(child.Id, includeSelf: true);
        var plan = child.GetMountPlan();
        if (plan.Parameters.Any(parameter => parameter.Key == "lowerdir"))
        {
            Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
                () => child.OpenPinnedMountPlan()).Code);
            return;
        }

        using (var pinned = child.OpenPinnedMountPlan())
        {
            Assert.AreEqual(MountPlanKind.FileSystem, pinned.Plan.Kind);
            _ = pinned.ToSandboxMount("/rootfs");
        }

        KeyValuePair<string, string?>[][] variants =
        [
            [.. plan.Parameters.Where(parameter => parameter.Key != "workdir")],
            [.. plan.Parameters.Select(parameter => parameter.Key == "lowerdir+"
                ? new KeyValuePair<string, string?>(parameter.Key, "/other") : parameter)],
            [.. plan.Parameters, new("index", "off")],
            [.. plan.Parameters.Where(parameter => parameter.Key != "index")],
            [.. plan.Parameters.Select(parameter => parameter.Key == "metacopy"
                ? new KeyValuePair<string, string?>(parameter.Key, "on") : parameter)],
            [.. plan.Parameters.Select(parameter => parameter.Key == "lowerdir+"
                ? new KeyValuePair<string, string?>("lowerdir", parameter.Value) : parameter)],
            [.. plan.Parameters, new("unknown", "value")],
        ];
        foreach (var parameters in variants)
        {
            var invalid = MountPlan.FileSystem("overlay", "overlay", parameters, MountPlanOptions.Default);
            Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
                () => PinnedSnapshotMountPlan.Create(test.Store, chain, invalid, writable: true)).Code);
        }

        var overLimit = new SnapshotChain([.. Enumerable.Repeat(chain.Entries[0], 60)]);
        Assert.AreEqual(StorageErrorCodes.Unsupported, Assert.ThrowsExactly<StorageException>(
            () => PinnedSnapshotMountPlan.Create(test.Store, overLimit, plan, writable: true)).Code);
    }

    public TestContext TestContext { get; set; } = null!;
}
