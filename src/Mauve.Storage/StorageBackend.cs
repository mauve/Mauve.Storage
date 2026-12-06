using Mauve.Storage.Trees;
using Microsoft.Extensions.Logging;

namespace Mauve.Storage;

/// <summary>
/// A storage backend implementation. The set of backends is closed: use
/// <c>OverlayBackend.Factory</c>, <c>BtrfsBackend.Factory</c>, or <c>ReflinkBackend.Factory</c>
/// from the corresponding <c>Mauve.Storage.*</c> package.
/// </summary>
public abstract class StorageBackendFactory
{
    private protected StorageBackendFactory()
    {
    }

    /// <summary>The backend kind this factory creates.</summary>
    public abstract StorageBackendKind Kind { get; }

    internal abstract BackendProbe Probe(BackendContext context);

    internal abstract StorageBackend Open(BackendContext context, BackendProbe probe);

    /// <inheritdoc />
    public override string ToString() => Kind.ToString();
}

/// <summary>The result of probing a backend on a store filesystem.</summary>
internal sealed record BackendProbe(bool Supported, StorageCapabilities Capabilities, string Reason)
{
    public static BackendProbe Unsupported(string reason) => new(false, StorageCapabilities.None, reason);
}

/// <summary>Store state shared with backends.</summary>
internal sealed class BackendContext(Fd root, string rootPath, StorageStoreOptions options, ILogger logger)
{
    public Fd Root { get; } = root;

    public string RootPath { get; } = rootPath;

    public StorageStoreOptions Options { get; } = options;

    public bool Rootless => Options.Identity is StorageIdentity.Rootless or StorageIdentity.MappedRootless;

    public bool MappedOwnership => Options.Identity == StorageIdentity.MappedRootless;

    public ILogger Logger { get; } = logger;
}

/// <summary>The ancestry of a snapshot, nearest first, with absolute data paths.</summary>
internal sealed record SnapshotChain(IReadOnlyList<SnapshotChainEntry> Entries);

/// <summary>One snapshot of a chain.</summary>
internal sealed record SnapshotChainEntry(string Id, string DataPath, string? WorkPath);

/// <summary>
/// Backend operations on snapshot directories. Every snapshot directory (<c>snapshots/&lt;id&gt;</c>)
/// holds its tree in <see cref="DataName"/>; overlay active snapshots also hold <see cref="WorkName"/>.
/// </summary>
internal abstract class StorageBackend(BackendContext context, StorageCapabilities capabilities) : IDisposable
{
    public const string DataName = "fs";

    public const string WorkName = "work";

    public BackendContext Context { get; } = context;

    public StorageCapabilities Capabilities { get; } = capabilities;

    public abstract StorageBackendKind Kind { get; }

    public abstract TreeFormat Format { get; }

    public virtual int MaximumChainDepth => 4096;

    internal virtual bool SameDirectory(Fd first, Fd second) =>
        Fs.Fstat(first).SameFile(Fs.Fstat(second));

    /// <summary>Creates an empty writable tree limited to <paramref name="quotaBytes"/> when set.</summary>
    /// <remarks>Backends apply the quota before populating the tree so that no entry escapes it.</remarks>
    public abstract void CreateEmpty(Fd snapshotDirectory, long? quotaBytes);

    /// <summary>Creates a writable tree derived from the snapshot in <paramref name="parentDirectory"/>, limited to <paramref name="quotaBytes"/> when set.</summary>
    public abstract void CreateChild(Fd snapshotDirectory, Fd parentDirectory, long? quotaBytes, CancellationToken cancellationToken);

    /// <summary>Makes a writable tree immutable (subject to <see cref="LayerImmutability"/>).</summary>
    public abstract void Commit(Fd snapshotDirectory);

    /// <summary>Restores a tree after an unpublished or durably rolled-back commit.</summary>
    public virtual void RollbackCommit(Fd snapshotDirectory)
    {
    }

    /// <summary>Removes the snapshot directory <paramref name="id"/> from <paramref name="snapshots"/>.</summary>
    public virtual void Remove(Fd snapshots, string id, CancellationToken cancellationToken) =>
        TreeRemover.Remove(snapshots, id, cancellationToken);

    /// <summary>Builds a mount plan; <paramref name="chain"/> starts with the snapshot itself when writable.</summary>
    public abstract MountPlan GetMountPlan(SnapshotChain chain, bool writable, MountPlanOptions options);

    /// <summary>Returns the bytes used by the snapshot's own data.</summary>
    public virtual long GetUsage(Fd snapshotDirectory)
    {
        using var data = Fs.TryOpenDirectory(snapshotDirectory, DataName);
        return data is null ? 0 : TreeUsage.Measure(data, CancellationToken.None);
    }

    public virtual void Dispose()
    {
    }
}
