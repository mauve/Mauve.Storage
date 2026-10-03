using System.Globalization;
using System.Text;
using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage.Overlay;

/// <summary>
/// The overlayfs storage backend. Each snapshot stores only its own changes (a delta tree with
/// overlay whiteouts and opaque markers); writable snapshots are mounted as an overlay of the
/// committed ancestors with the snapshot's tree as the upper directory.
/// </summary>
/// <remarks>
/// <para>
/// Works on any filesystem that supports overlay upper directories (ext4, XFS, btrfs) except
/// overlayfs itself. Quotas use ext4 or XFS project quotas when the filesystem enables them.
/// Rootless stores encode overlay metadata in <c>user.overlay.*</c> extended attributes and
/// mount with <c>userxattr</c>.
/// </para>
/// <para>
/// <see cref="LayerImmutability.Enforced"/> is mount-level for this backend: committed trees
/// are only ever exposed as read-only lower directories or read-only bind mounts.
/// </para>
/// <para>
/// Kernels 6.8 and later receive one <c>lowerdir+</c> parameter per layer, bounding chains at
/// 500 layers. Older kernels receive a single colon-separated <c>lowerdir</c> value, which the
/// kernel limits to 255 bytes, so the supported chain depth depends on the store root length.
/// </para>
/// </remarks>
public static class OverlayBackend
{
    /// <summary>The factory to add to <see cref="StorageStoreOptions.BackendFactories"/>.</summary>
    public static StorageBackendFactory Factory { get; } = new OverlayBackendFactory();
}

internal sealed class OverlayBackendFactory : StorageBackendFactory
{
    internal const int MaximumLayers = 500;

    internal const int MaximumParameterLength = 255;

    private static readonly Version LowerDirAppendVersion = new(6, 8);

    public override StorageBackendKind Kind => StorageBackendKind.Overlay;

    internal override BackendProbe Probe(BackendContext context)
    {
        if (!OverlayAvailable())
        {
            return BackendProbe.Unsupported("overlay is not listed in /proc/filesystems");
        }

        if (context.RootPath.AsSpan().IndexOfAny(":,\\") >= 0)
        {
            return BackendProbe.Unsupported("the store root path contains ':', ',' or '\\'");
        }

        var statfs = Fs.StatFs(context.Root);
        if (statfs.Type == LibC.OverlaySuperMagic)
        {
            return BackendProbe.Unsupported("the store root is on overlayfs");
        }

        var reason = ProbeTree(context.Root, context.Rootless ? OverlayTree.UserOpaque : OverlayTree.TrustedOpaque);
        if (reason is not null)
        {
            return BackendProbe.Unsupported(reason);
        }

        var capabilities = StorageCapabilities.None;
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

    internal override StorageBackend Open(BackendContext context, BackendProbe probe)
    {
        var useAppend = Environment.OSVersion.Version >= LowerDirAppendVersion;
        return new OverlayStorageBackend(context, probe.Capabilities, useAppend);
    }

    internal static int LegacyMaximumLayers(string rootPath)
    {
        var entryLength = Encoding.UTF8.GetByteCount(rootPath) + OverlayStorageBackend.LowerPathSuffixLength;
        return Math.Clamp((MaximumParameterLength + 1) / (entryLength + 1), 1, MaximumLayers);
    }

    private static bool OverlayAvailable()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/filesystems"))
            {
                if (line.AsSpan().TrimEnd().EndsWith("\toverlay", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return false;
    }

    private static string? ProbeTree(Fd root, string opaqueAttribute)
    {
        var name = Fs.TempName();
        Fs.Mkdir(root, name, 0x1C0);
        try
        {
            using var directory = Fs.OpenDirectory(root, name);
            if (LibC.MknodAt(directory.Value, "whiteout", LibC.SIfChr, 0) != 0)
            {
                return "cannot create overlay whiteouts (mknod c 0:0): " + Fs.Error("mknodat", "whiteout", System.Runtime.InteropServices.Marshal.GetLastPInvokeError()).Message;
            }

            Fs.Mkdir(directory, "opaque", 0x1C0);
            return Xattrs.TrySet(directory, "opaque", opaqueAttribute, "y"u8, out var errno)
                ? null
                : "cannot set " + opaqueAttribute + ": " + Fs.Error("setxattr", "opaque", errno).Message;
        }
        finally
        {
            TreeRemover.Remove(root, name, CancellationToken.None);
        }
    }
}

internal static class OverlayTree
{
    public const string TrustedOpaque = "trusted.overlay.opaque";

    public const string UserOpaque = "user.overlay.opaque";
}

internal sealed class OverlayStorageBackend(BackendContext context, StorageCapabilities capabilities, bool useLowerDirAppend) : StorageBackend(context, capabilities)
{
    internal const string ProjectName = "project";

    // "/snapshots/" + 32 hex characters + "/fs".
    internal const int LowerPathSuffixLength = 11 + 32 + 3;

    public bool UsesLowerDirAppend { get; } = useLowerDirAppend;

    public override StorageBackendKind Kind => StorageBackendKind.Overlay;

    public override TreeFormat Format => TreeFormat.Delta;

    public override int MaximumChainDepth =>
        (UsesLowerDirAppend ? OverlayBackendFactory.MaximumLayers : OverlayBackendFactory.LegacyMaximumLayers(Context.RootPath)) + 1;

    public override void CreateEmpty(Fd snapshotDirectory, long? quotaBytes) => CreateTrees(snapshotDirectory, quotaBytes);

    public override void CreateChild(Fd snapshotDirectory, Fd parentDirectory, long? quotaBytes, CancellationToken cancellationToken) =>
        CreateTrees(snapshotDirectory, quotaBytes);

    public override void Commit(Fd snapshotDirectory)
    {
        if (Fs.TryLstat(snapshotDirectory, WorkName, out _))
        {
            TreeRemover.Remove(snapshotDirectory, WorkName, CancellationToken.None);
        }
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
        var entries = chain.Entries;
        if (entries.Count == 0)
        {
            throw new StorageException(StorageErrorCodes.IoFailed, "an overlay mount plan requires at least one snapshot");
        }

        if (entries.Count == 1)
        {
            return MountPlan.Bind(entries[0].DataPath, !writable, options);
        }

        var parameters = new List<KeyValuePair<string, string?>>();
        var lowers = writable ? entries.Skip(1) : entries;
        if (UsesLowerDirAppend)
        {
            foreach (var lower in lowers)
            {
                parameters.Add(new("lowerdir+", lower.DataPath));
            }
        }
        else
        {
            var joined = string.Join(':', lowers.Select(lower => lower.DataPath));
            if (Encoding.UTF8.GetByteCount(joined) > OverlayBackendFactory.MaximumParameterLength)
            {
                throw new StorageException(StorageErrorCodes.ChainTooDeep, $"the overlay lowerdir value for {entries.Count} layers exceeds {OverlayBackendFactory.MaximumParameterLength} bytes on this kernel (lowerdir+ requires Linux 6.8)");
            }

            parameters.Add(new("lowerdir", joined));
        }

        if (writable)
        {
            parameters.Add(new("upperdir", entries[0].DataPath));
            parameters.Add(new("workdir", entries[0].WorkPath ?? throw new StorageException(StorageErrorCodes.IoFailed, "a writable overlay snapshot has no work directory")));
        }

        parameters.Add(new("index", "off"));
        // "off" becomes "follow" under the default redirect_always_follow module parameter, which conflicts
        // with userxattr; "nofollow" also ignores any redirect xattr that reached a lower layer.
        parameters.Add(new("redirect_dir", "nofollow"));
        parameters.Add(new("metacopy", "off"));
        if (Context.Rootless)
        {
            parameters.Add(new("userxattr", null));
        }

        return MountPlan.FileSystem("overlay", "overlay", parameters, writable ? options : options with { ReadOnly = true });
    }

    private void CreateTrees(Fd snapshotDirectory, long? quotaBytes)
    {
        Fs.Mkdir(snapshotDirectory, DataName, 0x1ED);
        Fs.Mkdir(snapshotDirectory, WorkName, 0x1C0);
        if (quotaBytes is not { } bytes)
        {
            return;
        }

        using var data = Fs.OpenDirectory(snapshotDirectory, DataName);
        using var work = Fs.OpenDirectory(snapshotDirectory, WorkName);
        var projectId = ProjectQuota.Apply(Context.Root, [data, work], bytes);
        Fs.WriteFileAtomic(snapshotDirectory, ProjectName, Encoding.ASCII.GetBytes(projectId.ToString(CultureInfo.InvariantCulture)));
    }
}
