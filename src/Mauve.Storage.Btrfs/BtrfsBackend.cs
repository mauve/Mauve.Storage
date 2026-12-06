using System.Runtime.InteropServices;
using System.Text;
using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage.Btrfs;

/// <summary>
/// The btrfs storage backend. Each snapshot is a btrfs subvolume holding a complete tree; children
/// are created as copy-on-write subvolume snapshots of their parent, so preparing a container is a
/// constant-time operation regardless of image size.
/// </summary>
/// <remarks>
/// <para>
/// The store root must be on btrfs. With <see cref="LayerImmutability.Enforced"/>, committed
/// subvolumes are additionally marked read-only with the subvolume read-only flag.
/// </para>
/// <para>
/// Quotas use qgroup exclusive-byte limits and require <c>btrfs quota enable</c> on the
/// filesystem and root. Rootless stores delete subvolumes by removing their contents and the
/// empty subvolume directory, which needs no privilege.
/// </para>
/// </remarks>
public static class BtrfsBackend
{
    /// <summary>The factory to add to <see cref="StorageStoreOptions.BackendFactories"/>.</summary>
    public static StorageBackendFactory Factory { get; } = new BtrfsBackendFactory();
}

internal sealed class BtrfsBackendFactory : StorageBackendFactory
{
    public override StorageBackendKind Kind => StorageBackendKind.Btrfs;

    internal override BackendProbe Probe(BackendContext context)
    {
        if (Fs.StatFs(context.Root).Type != LibC.BtrfsSuperMagic)
        {
            return BackendProbe.Unsupported("the store root is not on btrfs");
        }

        var capabilities = StorageCapabilities.NativeSnapshots;
        if (context.Options.Immutability == LayerImmutability.Enforced)
        {
            capabilities |= StorageCapabilities.EnforcedImmutability;
        }

        if (context.Rootless)
        {
            capabilities |= StorageCapabilities.Rootless;
        }
        else if (BtrfsInterop.QuotasEnabled(context.Root))
        {
            capabilities |= StorageCapabilities.Quota;
        }

        return new BackendProbe(true, capabilities, string.Empty);
    }

    internal override StorageBackend Open(BackendContext context, BackendProbe probe) =>
        new BtrfsStorageBackend(context, probe.Capabilities);
}

internal sealed class BtrfsStorageBackend(BackendContext context, StorageCapabilities capabilities) : StorageBackend(context, capabilities)
{
    public override StorageBackendKind Kind => StorageBackendKind.Btrfs;

    public override TreeFormat Format => TreeFormat.Full;

    internal override bool SameDirectory(Fd first, Fd second)
    {
        var firstStat = Fs.Fstat(first);
        var secondStat = Fs.Fstat(second);
        if (firstStat.Inode == 256 || secondStat.Inode == 256)
        {
            return firstStat.Inode == 256 && secondStat.Inode == 256 &&
                SameSubvolumeRoot(firstStat, BtrfsInterop.SubvolumeId(first),
                    secondStat, BtrfsInterop.SubvolumeId(second));
        }

        return firstStat.SameFile(secondStat);
    }

    internal static bool SameSubvolumeRoot(
        FsStat first, ulong firstSubvolumeId, FsStat second, ulong secondSubvolumeId) =>
        first.SameFile(second) &&
        first.Inode == 256 && second.Inode == 256 && firstSubvolumeId == secondSubvolumeId;

    public override void CreateEmpty(Fd snapshotDirectory, long? quotaBytes)
    {
        BtrfsInterop.CreateSubvolume(snapshotDirectory, DataName);
        ApplyQuota(snapshotDirectory, quotaBytes);
    }

    public override void CreateChild(Fd snapshotDirectory, Fd parentDirectory, long? quotaBytes, CancellationToken cancellationToken)
    {
        using (var source = Fs.OpenDirectory(parentDirectory, DataName))
        {
            BtrfsInterop.CreateSnapshot(source, snapshotDirectory, DataName);
        }

        ApplyQuota(snapshotDirectory, quotaBytes);
    }

    public override void Commit(Fd snapshotDirectory)
    {
        if (Context.Options.Immutability != LayerImmutability.Enforced)
        {
            return;
        }

        using var data = Fs.OpenDirectory(snapshotDirectory, DataName);
        BtrfsInterop.SetReadOnly(data, true);
    }

    public override void RollbackCommit(Fd snapshotDirectory)
    {
        if (Context.Options.Immutability != LayerImmutability.Enforced)
        {
            return;
        }

        using var data = Fs.OpenDirectory(snapshotDirectory, DataName);
        BtrfsInterop.SetReadOnly(data, false);
    }

    public override void Remove(Fd snapshots, string id, CancellationToken cancellationToken)
    {
        using (var directory = Fs.TryOpenDirectory(snapshots, id))
        {
            if (directory != null && Fs.TryLstat(directory, DataName, out _) && !BtrfsInterop.TryDestroySubvolume(directory, DataName))
            {
                RemoveUnprivileged(directory, cancellationToken);
            }
        }

        base.Remove(snapshots, id, cancellationToken);
    }

    public override MountPlan GetMountPlan(SnapshotChain chain, bool writable, MountPlanOptions options)
    {
        if (chain.Entries.Count == 0)
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "a btrfs mount plan requires at least one snapshot");
        }

        return MountPlan.Bind(chain.Entries[0].DataPath, !writable, options);
    }

    private static void RemoveUnprivileged(Fd directory, CancellationToken cancellationToken)
    {
        using (var data = Fs.TryOpenDirectory(directory, DataName))
        {
            if (data != null && BtrfsInterop.IsSubvolume(data))
            {
                BtrfsInterop.SetReadOnly(data, false);
            }
        }

        // Unprivileged owners may rmdir an empty subvolume, so emptying it is sufficient.
        TreeRemover.Remove(directory, DataName, cancellationToken);
    }

    private void ApplyQuota(Fd snapshotDirectory, long? quotaBytes)
    {
        if (quotaBytes is not { } bytes)
        {
            return;
        }

        using var data = Fs.OpenDirectory(snapshotDirectory, DataName);
        BtrfsInterop.LimitExclusive(Context.Root, BtrfsInterop.SubvolumeId(data), bytes);
    }
}

/// <summary>btrfs ioctl bindings (<c>linux/btrfs.h</c>).</summary>
internal static unsafe class BtrfsInterop
{
    private const nuint SnapCreateV2 = 0x50009417;
    private const nuint SubvolCreateV2 = 0x50009418;
    private const nuint SnapDestroy = 0x5000940F;
    private const nuint SubvolGetFlags = 0x80089419;
    private const nuint SubvolSetFlags = 0x4008941A;
    private const nuint InoLookup = 0xD0009412;
    private const nuint QgroupLimit = 0x8030942B;
    private const nuint FsInfo = 0x8400941F;
    private const ulong SubvolReadOnly = 2;
    private const ulong QgroupLimitMaximumExclusive = 2;
    private const ulong FirstFreeObjectId = 256;
    private const int NameLength = 4040;
    private const int Eperm = 1;
    private const int Eacces = 13;
    private const int Enotempty = 39;

    public static void CreateSubvolume(Fd directory, string name)
    {
        var arguments = default(VolumeArgumentsV2);
        SetName(ref arguments, name);
        if (LibC.Ioctl(directory.Value, SubvolCreateV2, &arguments) != 0)
        {
            throw Fs.LastError("BTRFS_IOC_SUBVOL_CREATE_V2", name);
        }
    }

    public static void CreateSnapshot(Fd source, Fd directory, string name)
    {
        var arguments = default(VolumeArgumentsV2);
        arguments.Fd = source.Value;
        SetName(ref arguments, name);
        if (LibC.Ioctl(directory.Value, SnapCreateV2, &arguments) != 0)
        {
            throw Fs.LastError("BTRFS_IOC_SNAP_CREATE_V2", name);
        }
    }

    /// <summary>Destroys a subvolume; returns false when the caller lacks privilege or the subvolume has nested subvolumes.</summary>
    public static bool TryDestroySubvolume(Fd directory, string name)
    {
        var arguments = default(VolumeArgumentsV2);
        SetName(ref arguments, name);
        if (LibC.Ioctl(directory.Value, SnapDestroy, &arguments) == 0)
        {
            return true;
        }

        var errno = Marshal.GetLastPInvokeError();
        return errno is Eperm or Eacces or Enotempty or LibC.Einval
            ? false
            : throw Fs.Error("BTRFS_IOC_SNAP_DESTROY", name, errno);
    }

    public static bool IsSubvolume(Fd directory)
    {
        var stat = Fs.Fstat(directory);
        return stat.Inode == FirstFreeObjectId;
    }

    public static void SetReadOnly(Fd subvolume, bool readOnly)
    {
        ulong flags;
        if (LibC.Ioctl(subvolume.Value, SubvolGetFlags, &flags) != 0)
        {
            throw Fs.LastError("BTRFS_IOC_SUBVOL_GETFLAGS", string.Empty);
        }

        flags = readOnly ? flags | SubvolReadOnly : flags & ~SubvolReadOnly;
        if (LibC.Ioctl(subvolume.Value, SubvolSetFlags, &flags) != 0)
        {
            throw Fs.LastError("BTRFS_IOC_SUBVOL_SETFLAGS", string.Empty);
        }
    }

    public static ulong SubvolumeId(Fd subvolume)
    {
        var arguments = default(InoLookupArguments);
        arguments.ObjectId = FirstFreeObjectId;
        return LibC.Ioctl(subvolume.Value, InoLookup, &arguments) != 0
            ? throw Fs.LastError("BTRFS_IOC_INO_LOOKUP", string.Empty, StorageErrorCodes.QuotaUnavailable)
            : arguments.TreeId;
    }

    public static void LimitExclusive(Fd fileSystem, ulong subvolumeId, long bytes)
    {
        var arguments = new QgroupLimitArguments
        {
            QgroupId = subvolumeId,
            Flags = QgroupLimitMaximumExclusive,
            MaximumExclusive = (ulong)bytes,
        };
        if (LibC.Ioctl(fileSystem.Value, QgroupLimit, &arguments) != 0)
        {
            throw Fs.LastError("BTRFS_IOC_QGROUP_LIMIT", string.Empty, StorageErrorCodes.QuotaUnavailable);
        }
    }

    /// <summary>Returns true when qgroups are enabled (<c>/sys/fs/btrfs/&lt;fsid&gt;/qgroups</c> exists).</summary>
    public static bool QuotasEnabled(Fd fileSystem)
    {
        var arguments = default(FsInfoArguments);
        if (LibC.Ioctl(fileSystem.Value, FsInfo, &arguments) != 0)
        {
            return false;
        }

        var id = new Guid(new ReadOnlySpan<byte>(arguments.FsId, 16), bigEndian: true);
        return Directory.Exists("/sys/fs/btrfs/" + id.ToString("D") + "/qgroups");
    }

    private static void SetName(ref VolumeArgumentsV2 arguments, string name)
    {
        fixed (byte* buffer = arguments.Name)
        {
            var destination = new Span<byte>(buffer, NameLength - 1);
            if (!Encoding.UTF8.TryGetBytes(name, destination, out _))
            {
                throw new StorageException(StorageErrorCodes.IoFailed, "btrfs subvolume name is too long");
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VolumeArgumentsV2
    {
        public long Fd;
        public ulong TransactionId;
        public ulong Flags;
        public fixed ulong Unused[4];
        public fixed byte Name[NameLength];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InoLookupArguments
    {
        public ulong TreeId;
        public ulong ObjectId;
        public fixed byte Name[4080];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QgroupLimitArguments
    {
        public ulong QgroupId;
        public ulong Flags;
        public ulong MaximumReferenced;
        public ulong MaximumExclusive;
        public ulong ReservedReferenced;
        public ulong ReservedExclusive;
    }

    [StructLayout(LayoutKind.Sequential, Size = 1024)]
    private struct FsInfoArguments
    {
        public ulong MaximumId;
        public ulong DeviceCount;
        public fixed byte FsId[16];
    }
}
