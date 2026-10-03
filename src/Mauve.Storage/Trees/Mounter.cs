using System.Runtime.InteropServices;
using Mauve.Storage.Interop;

namespace Mauve.Storage.Trees;

/// <summary>Applies a <see cref="MountPlan"/> in the caller's mount namespace with the new mount API.</summary>
internal static class Mounter
{
    public static void Mount(MountPlan plan, string target)
    {
        int mountFd;
        if (plan.Kind == MountPlanKind.Bind)
        {
            mountFd = LibC.OpenTree(LibC.AtFdCwd, plan.Source, LibC.OpenTreeClone | LibC.OCloexec);
            if (mountFd < 0)
            {
                throw Fs.LastError("open_tree", plan.Source, StorageErrorCodes.MountFailed);
            }

            try
            {
                var attributes = new LibC.MountAttr { AttrSet = Attributes(plan) };
                if (LibC.MountSetAttr(mountFd, LibC.AtEmptyPath, attributes) != 0)
                {
                    throw Fs.LastError("mount_setattr", plan.Source, StorageErrorCodes.MountFailed);
                }
            }
            catch
            {
                _ = LibC.Close(mountFd);
                throw;
            }
        }
        else
        {
            var contextFd = LibC.FsOpen(plan.FileSystemType, LibC.FsOpenCloexec);
            if (contextFd < 0)
            {
                throw Fs.LastError("fsopen", plan.FileSystemType, StorageErrorCodes.MountFailed);
            }

            try
            {
                if (plan.Source.Length > 0)
                {
                    Configure(contextFd, LibC.FsConfigSetString, "source", plan.Source);
                }

                foreach (var parameter in plan.Parameters)
                {
                    Configure(contextFd, parameter.Value is null ? LibC.FsConfigSetFlag : LibC.FsConfigSetString, parameter.Key, parameter.Value);
                }

                Configure(contextFd, LibC.FsConfigCmdCreate, null, null);
                mountFd = LibC.FsMount(contextFd, LibC.FsMountCloexec, (uint)Attributes(plan));
                if (mountFd < 0)
                {
                    throw Fs.LastError("fsmount", plan.FileSystemType, StorageErrorCodes.MountFailed);
                }
            }
            finally
            {
                _ = LibC.Close(contextFd);
            }
        }

        try
        {
            if (LibC.MoveMount(mountFd, string.Empty, LibC.AtFdCwd, target, LibC.MoveMountFromEmptyPath) != 0)
            {
                throw Fs.LastError("move_mount", target, StorageErrorCodes.MountFailed);
            }
        }
        finally
        {
            _ = LibC.Close(mountFd);
        }
    }

    private static ulong Attributes(MountPlan plan) =>
        (plan.ReadOnly ? LibC.MountAttrReadOnly : 0) |
        (plan.NoSetUid ? LibC.MountAttrNoSetUid : 0) |
        (plan.NoDevices ? LibC.MountAttrNoDevices : 0) |
        (plan.NoExecute ? LibC.MountAttrNoExec : 0);

    private static void Configure(int fd, uint command, string? key, string? value)
    {
        if (LibC.FsConfig(fd, command, key, value) != 0)
        {
            throw Fs.Error("fsconfig", key ?? "create", Marshal.GetLastPInvokeError(), StorageErrorCodes.MountFailed);
        }
    }
}

/// <summary>ext4 and XFS project quotas applied to snapshot directories.</summary>
internal static unsafe class ProjectQuota
{
    private const uint MinimumProjectId = 1u << 20;
    private const uint MaximumProjectId = (1u << 31) - 1;

    /// <summary>Returns true when the filesystem of <paramref name="directory"/> has project quota accounting enabled.</summary>
    public static bool IsAvailable(Fd directory)
    {
        LibC.QuotaInfo info;
        return LibC.QuotactlFd(directory.Value, LibC.QGetInfo, LibC.PrjQuota, 0, &info) == 0;
    }

    /// <summary>Assigns a fresh project to the given directories (inherited by new entries) and limits its blocks.</summary>
    public static uint Apply(Fd quotaTarget, IReadOnlyList<Fd> directories, long bytes)
    {
        var projectId = MinimumProjectId + (uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32((int)(MaximumProjectId - MinimumProjectId));
        foreach (var directory in directories)
        {
            LibC.FsXattr attributes;
            if (LibC.Ioctl(directory.Value, LibC.FsIocGetXattr, &attributes) != 0)
            {
                throw Fs.LastError("FS_IOC_FSGETXATTR", string.Empty, StorageErrorCodes.QuotaUnavailable);
            }

            attributes.ProjectId = projectId;
            attributes.XFlags |= LibC.FsXflagProjectInherit;
            if (LibC.Ioctl(directory.Value, LibC.FsIocSetXattr, &attributes) != 0)
            {
                throw Fs.LastError("FS_IOC_FSSETXATTR", string.Empty, StorageErrorCodes.QuotaUnavailable);
            }
        }

        var limit = new LibC.DiskQuotaBlock
        {
            BlockHardLimit = (ulong)((bytes + 1023) / 1024),
            BlockSoftLimit = (ulong)((bytes + 1023) / 1024),
            Valid = LibC.QifBlockLimits,
        };
        if (LibC.QuotactlFd(quotaTarget.Value, LibC.QSetQuota, LibC.PrjQuota, projectId, &limit) != 0)
        {
            throw Fs.LastError("quotactl_fd", string.Empty, StorageErrorCodes.QuotaUnavailable);
        }

        return projectId;
    }

    /// <summary>Clears the limit of a project; failures are ignored because the project is being discarded.</summary>
    public static void Clear(Fd quotaTarget, uint projectId)
    {
        var limit = new LibC.DiskQuotaBlock { Valid = LibC.QifBlockLimits };
        _ = LibC.QuotactlFd(quotaTarget.Value, LibC.QSetQuota, LibC.PrjQuota, projectId, &limit);
    }
}
