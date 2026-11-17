namespace Mauve.Storage.Tests;

public sealed class PinnedSnapshotMountPlanTests
{
    [FeatureFact("FEAT-21", "FEAT-21-024")]
    public async Task Full_tree_plan_is_disposable_and_rejects_use_after_disposal()
    {
        var test = await TestStore.CreateAsync().ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var active = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pinned/full"), null, null, test.Lease).ConfigureAwait(false);
        await using var activeScope = active.ConfigureAwait(false);
        var plan = active.OpenPinnedMountPlan(new MountPlanOptions { ReadOnly = true, NoExecute = true });
        Assert.Equal(MountPlanKind.Bind, plan.Plan.Kind);
        Assert.True(plan.Plan.ReadOnly);
        Assert.True(plan.Plan.NoExecute);
        _ = plan.ToSandboxMount("/workspace");
        plan.Dispose();
        plan.Dispose();
        _ = Assert.Throws<ObjectDisposedException>(() => plan.Plan);
        _ = Assert.Throws<ObjectDisposedException>(() => plan.ToSandboxMount("/workspace"));
    }

    [FeatureFact("FEAT-21", "FEAT-21-024")]
    public async Task Overlay_plan_rejects_incomplete_unsupported_or_changed_parameters()
    {
        var test = await TestStore.CreateAsync(StorageBackendKind.Overlay).ConfigureAwait(false);
        await using var testScope = test.ConfigureAwait(false);
        var key = SnapshotKey.Create("pinned/parent");
        var parent = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pinned/parent-active"), null, null, test.Lease).ConfigureAwait(false);
        await using (parent.ConfigureAwait(false))
        {
            _ = await parent.CommitAsync(key).ConfigureAwait(false);
        }

        var child = await test.Store.Snapshots.PrepareAsync(
            SnapshotKey.Create("pinned/child"), key, null, test.Lease).ConfigureAwait(false);
        await using var childScope = child.ConfigureAwait(false);
        var chain = test.Store.Snapshots.BuildChain(child.Id, includeSelf: true);
        var plan = child.GetMountPlan();
        if (plan.Parameters.Any(parameter => parameter.Key == "lowerdir"))
        {
            Assert.Equal(StorageErrorCodes.Unsupported, Assert.Throws<StorageException>(
                () => child.OpenPinnedMountPlan()).Code);
            return;
        }

        using (var pinned = child.OpenPinnedMountPlan())
        {
            Assert.Equal(MountPlanKind.FileSystem, pinned.Plan.Kind);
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
            Assert.Equal(StorageErrorCodes.Unsupported, Assert.Throws<StorageException>(
                () => PinnedSnapshotMountPlan.Create(test.Store, chain, invalid)).Code);
        }

        var overLimit = new SnapshotChain([.. Enumerable.Repeat(chain.Entries[0], 60)]);
        Assert.Equal(StorageErrorCodes.Unsupported, Assert.Throws<StorageException>(
            () => PinnedSnapshotMountPlan.Create(test.Store, overLimit, plan)).Code);
    }
}
