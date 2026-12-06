using Mauve.Sandbox;
using Mauve.Storage.Trees;
using Microsoft.Win32.SafeHandles;

namespace Mauve.Storage;

/// <summary>
/// An active-snapshot or committed-view mount plan with owned directory handles. The snapshot and
/// store must remain alive until sandbox execution and this plan's disposal complete.
/// </summary>
public sealed class PinnedSnapshotMountPlan : IDisposable
{
    private readonly MountPlan _plan;
    private readonly List<SafeFileHandle> _directories;
    private readonly IReadOnlyList<SandboxFileSystemParameter> _parameters;
    private readonly bool _exposePathPlan;
    private bool _disposed;

    private PinnedSnapshotMountPlan(
        MountPlan plan,
        List<SafeFileHandle> directories,
        IReadOnlyList<SandboxFileSystemParameter> parameters,
        bool exposePathPlan)
    {
        _plan = plan;
        _directories = directories;
        _parameters = parameters;
        _exposePathPlan = exposePathPlan;
    }

    /// <summary>The pathname-based plan, available only when the store was opened by path.</summary>
    public MountPlan Plan
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_exposePathPlan)
            {
                throw new InvalidOperationException("Pathname mount plans are unavailable for descriptor-rooted stores.");
            }

            return _plan;
        }
    }

    /// <summary>Mount restrictions without exposing pathname-based mount inputs.</summary>
    public SandboxMountOptions Options
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _plan.SandboxOptions;
        }
    }

    /// <summary>Configures a sandbox root using the pinned snapshot directories.</summary>
    public void ApplyTo(SandboxBuilder builder)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(builder);
        if (_plan.Kind == MountPlanKind.Bind)
        {
            _ = builder.WithRootFileSystemHandle(_directories[0], _plan.SandboxOptions);
        }
        else
        {
            _ = builder.WithRootFileSystemMount(_plan.FileSystemType, _plan.Source, _parameters, _plan.SandboxOptions);
        }
    }

    /// <summary>Creates a sandbox mount using the pinned snapshot directories.</summary>
    public SandboxMount ToSandboxMount(string target)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _plan.Kind == MountPlanKind.Bind
            ? SandboxMount.BindDirectoryHandle(_directories[0], target, _plan.SandboxOptions)
            : SandboxMount.FileSystem(_plan.FileSystemType, _plan.Source, _parameters, target, _plan.SandboxOptions);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            foreach (var directory in _directories)
            {
                directory.Dispose();
            }
        }
    }

    internal void RequireMatchingRoots(IReadOnlyList<Fd> roots, StorageBackend backend)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_plan.ReadOnly || _directories.Count != roots.Count)
        {
            throw new StorageException(StorageErrorCodes.LayerRejected, "the snapshot mount does not match the reader");
        }

        for (var index = 0; index < roots.Count; index++)
        {
            using var mounted = Fs.OpenRootDirectory(_directories[index]);
            if (!backend.SameDirectory(mounted, roots[index]))
            {
                throw new StorageException(StorageErrorCodes.LayerRejected, "the snapshot mount does not match the reader");
            }
        }
    }

    internal static PinnedSnapshotMountPlan Create(StorageStore store, SnapshotChain chain, MountPlan plan, bool writable)
    {
        var directories = new List<SafeFileHandle>();
        try
        {
            if (!writable && !plan.ReadOnly)
            {
                throw new StorageException(StorageErrorCodes.Unsupported, "a committed view mount plan must be read-only");
            }

            if (plan.Kind == MountPlanKind.Bind && chain.Entries.Count > 0 &&
                plan.Source == chain.Entries[0].DataPath)
            {
                directories.Add(OpenDirectory(store, chain.Entries[0].Id, StorageBackend.DataName));
                return new PinnedSnapshotMountPlan(plan, directories, [], !store.IsPinnedRoot);
            }

            if (store.Backend.Kind != StorageBackendKind.Overlay || plan.Kind != MountPlanKind.FileSystem ||
                plan.FileSystemType != "overlay" || plan.Source != "overlay" ||
                chain.Entries.Count < 2 || chain.Entries.Count + (writable ? 1 : 0) > 60)
            {
                throw new StorageException(StorageErrorCodes.Unsupported, "the snapshot cannot be mounted using bounded directory descriptors");
            }

            var parameters = new List<SandboxFileSystemParameter>();
            var nextLower = writable ? 1 : 0;
            var upper = false;
            var work = false;
            var options = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parameter in plan.Parameters)
            {
                string? id = null;
                string? name = null;
                switch (parameter.Key)
                {
                    case "lowerdir+" when nextLower < chain.Entries.Count &&
                        parameter.Value == chain.Entries[nextLower].DataPath:
                        id = chain.Entries[nextLower++].Id;
                        name = StorageBackend.DataName;
                        break;
                    case "upperdir" when writable && !upper && parameter.Value == chain.Entries[0].DataPath:
                        upper = true;
                        id = chain.Entries[0].Id;
                        name = StorageBackend.DataName;
                        break;
                    case "workdir" when writable && !work && parameter.Value == chain.Entries[0].WorkPath:
                        work = true;
                        id = chain.Entries[0].Id;
                        name = StorageBackend.WorkName;
                        break;
                    case "index" when parameter.Value == "off" && options.Add(parameter.Key):
                    case "redirect_dir" when parameter.Value == "nofollow" && options.Add(parameter.Key):
                    case "metacopy" when parameter.Value == "off" && options.Add(parameter.Key):
                        parameters.Add(SandboxFileSystemParameter.String(parameter.Key, parameter.Value));
                        break;
                    case "userxattr" when parameter.Value is null && store.IsRootless &&
                        options.Add(parameter.Key):
                        parameters.Add(SandboxFileSystemParameter.Flag(parameter.Key));
                        break;
                    default:
                        throw new StorageException(StorageErrorCodes.Unsupported, "the overlay mount plan contains unsupported parameters");
                }

                if (id is not null && name is not null)
                {
                    var directory = OpenDirectory(store, id, name);
                    directories.Add(directory);
                    parameters.Add(SandboxFileSystemParameter.Directory(parameter.Key, directory));
                }
            }

            if (nextLower != chain.Entries.Count || (writable && (!upper || !work)) ||
                !options.Contains("index") || !options.Contains("redirect_dir") || !options.Contains("metacopy") ||
                (store.IsRootless && !options.Contains("userxattr")))
            {
                throw new StorageException(StorageErrorCodes.Unsupported, "the overlay mount plan does not contain its complete directory chain");
            }

            return new PinnedSnapshotMountPlan(plan, directories, parameters, !store.IsPinnedRoot);
        }
        catch
        {
            foreach (var directory in directories)
            {
                directory.Dispose();
            }

            throw;
        }
    }

    private static SafeFileHandle OpenDirectory(StorageStore store, string id, string name) =>
        Fs.OpenHandle(store.Layout.Snapshots, id + "/" + name,
            Interop.LibC.OReadOnly | Interop.LibC.ODirectory);
}
