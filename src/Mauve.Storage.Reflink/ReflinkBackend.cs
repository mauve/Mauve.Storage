using System.Globalization;
using System.Text;
using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage.Reflink;

/// <summary>
/// The reflink storage backend. Each snapshot holds a complete tree; children are created by
/// walking the parent tree and cloning file data with <c>FICLONE</c>, so file contents share
/// extents until modified.
/// </summary>
/// <remarks>
/// <para>
/// Requires a filesystem with reflink support (XFS with <c>reflink=1</c>, btrfs, bcachefs).
/// Opening fails closed with <c>MS-STORAGE-0002</c> elsewhere unless
/// <see cref="StorageStoreOptions.AllowCopyFallback"/> is set, in which case file data is copied.
/// Preparing a container costs one metadata walk of the parent tree.
/// </para>
/// <para>
/// <see cref="LayerImmutability.Enforced"/> is mount-level for this backend: committed trees
/// are only ever exposed through read-only bind mounts, and children are independent clones.
/// Quotas use XFS or ext4 project quotas when enabled; cloned extents count fully toward the quota.
/// </para>
/// </remarks>
public static class ReflinkBackend
{
    /// <summary>The factory to add to <see cref="StorageStoreOptions.BackendFactories"/>.</summary>
    public static StorageBackendFactory Factory { get; } = new ReflinkBackendFactory();
}

internal sealed class ReflinkBackendFactory : StorageBackendFactory
{
    public override StorageBackendKind Kind => StorageBackendKind.Reflink;

    internal override BackendProbe Probe(BackendContext context)
    {
        var capabilities = StorageCapabilities.None;
        if (!SupportsClone(context.Root))
        {
            if (!context.Options.AllowCopyFallback)
            {
                return BackendProbe.Unsupported("the store filesystem does not support FICLONE and AllowCopyFallback is not set");
            }

            capabilities |= StorageCapabilities.CopyFallback;
        }
        else
        {
            capabilities |= StorageCapabilities.Reflink;
        }

        if (context.Options.Immutability == LayerImmutability.Enforced)
        {
            capabilities |= StorageCapabilities.EnforcedImmutability;
        }

        if (context.Rootless)
        {
            capabilities |= StorageCapabilities.Rootless;
        }
        else if (ProjectQuota.IsAvailable(context.Root))
        {
            capabilities |= StorageCapabilities.Quota;
        }

        return new BackendProbe(true, capabilities, string.Empty);
    }

    internal override StorageBackend Open(BackendContext context, BackendProbe probe) =>
        new ReflinkStorageBackend(context, probe.Capabilities);

    private static bool SupportsClone(Fd root)
    {
        var name = Fs.TempName();
        Fs.Mkdir(root, name, 0x1C0);
        try
        {
            using var directory = Fs.OpenDirectory(root, name);
            using var source = Fs.Open(directory, "source", LibC.OReadWrite | LibC.OCreate | LibC.OExclusive, 0x180);
            Fs.WriteAll(source, "mauve-storage-reflink-probe"u8);
            using var destination = Fs.Open(directory, "destination", LibC.OReadWrite | LibC.OCreate | LibC.OExclusive, 0x180);
            return LibC.IoctlValue(destination.Value, LibC.Ficlone, source.Value) == 0;
        }
        finally
        {
            TreeRemover.Remove(root, name, CancellationToken.None);
        }
    }
}

internal sealed class ReflinkStorageBackend(BackendContext context, StorageCapabilities capabilities) : StorageBackend(context, capabilities)
{
    internal const string ProjectName = "project";

    public override StorageBackendKind Kind => StorageBackendKind.Reflink;

    public override TreeFormat Format => TreeFormat.Full;

    public override void CreateEmpty(Fd snapshotDirectory, long? quotaBytes) => CreateData(snapshotDirectory, quotaBytes);

    public override void CreateChild(Fd snapshotDirectory, Fd parentDirectory, long? quotaBytes, CancellationToken cancellationToken)
    {
        CreateData(snapshotDirectory, quotaBytes);
        using var source = Fs.OpenDirectory(parentDirectory, DataName);
        using var destination = Fs.OpenDirectory(snapshotDirectory, DataName);
        new TreeCloner(preserveOwnership: !Context.Rootless || Context.MappedOwnership, allowCopy: Capabilities.HasFlag(StorageCapabilities.CopyFallback))
            .CloneContents(source, destination, cancellationToken);
    }

    public override void Commit(Fd snapshotDirectory)
    {
    }

    public override void Remove(Fd snapshots, string id, CancellationToken cancellationToken)
    {
        using (var directory = Fs.TryOpenDirectory(snapshots, id))
        {
            if (directory != null && Fs.TryReadSmallFile(directory, ProjectName, out var content) &&
                uint.TryParse(content.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var projectId))
            {
                ProjectQuota.Clear(Context.Root, projectId);
            }
        }

        base.Remove(snapshots, id, cancellationToken);
    }

    public override MountPlan GetMountPlan(SnapshotChain chain, bool writable, MountPlanOptions options)
    {
        if (chain.Entries.Count == 0)
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "a reflink mount plan requires at least one snapshot");
        }

        return MountPlan.Bind(chain.Entries[0].DataPath, !writable, options);
    }

    private void CreateData(Fd snapshotDirectory, long? quotaBytes)
    {
        Fs.Mkdir(snapshotDirectory, DataName, 0x1ED);
        if (quotaBytes is not { } bytes)
        {
            return;
        }

        using var data = Fs.OpenDirectory(snapshotDirectory, DataName);
        var projectId = ProjectQuota.Apply(Context.Root, [data], bytes);
        Fs.WriteFileAtomic(snapshotDirectory, ProjectName, Encoding.ASCII.GetBytes(projectId.ToString(CultureInfo.InvariantCulture)));
    }
}
