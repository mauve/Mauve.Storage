# Mauve.Storage

`Mauve.Storage` is a .NET library that stores OCI image content for isolated
processes. It keeps blobs by digest, unpacks image layers into shared read-only
snapshots, and creates writable container root filesystems on top of them.
Containers can be committed back into new layers and OCI layer blobs.

The requirements are in
[FEAT-21](https://github.com/mauve/Mauve.Storage/blob/main/docs/Requirements/FEAT-21-Mauve-Storage.md). The design decisions
are in
[ADR-0020](https://github.com/mauve/Mauve.Storage/blob/main/docs/Architecture/ADR-0020-reusable-oci-storage.md).
Diagnostic codes use the `MS-STORAGE-NNNN` prefix and are listed in
[ERROR_CODES.md](https://github.com/mauve/Mauve.Storage/blob/main/docs/ERROR_CODES.md).

## Packages

| Package | Contents |
|---|---|
| `Mauve.Storage` | `StorageStore`, blobs, snapshots, references, leases, garbage collection, mount plans, the backend SPI |
| `Mauve.Storage.Oci` | `OciLayerStore`: layer unpack (gzip, zstd, uncompressed), unpack policies, commit, diff export |
| `Mauve.Storage.Overlay` | overlayfs layer directories (ext4, XFS, tmpfs; project quotas on ext4 and XFS) |
| `Mauve.Storage.Btrfs` | btrfs subvolumes, read-only snapshots, qgroup quotas |
| `Mauve.Storage.Reflink` | `FICLONE` tree clones (btrfs, XFS); an explicit copy fallback for tests |

The packages depend only on the BCL,
`Microsoft.Extensions.Logging.Abstractions`, `Mauve.Sandbox` (for mount plans),
and a pinned, statically linked libzstd. They never depend on `Mauve.Fleet`.

## Concepts

- **Blob:** content addressed by `Digest` (`sha256:` or `sha512:`). Ingest
  verifies the digest and size before the blob becomes visible.
- **Snapshot:** a directory tree named by a `SnapshotKey`. An *active*
  snapshot is writable; `CommitAsync` turns it into an immutable *committed*
  snapshot that other snapshots can use as their parent. A *view* is a
  read-only snapshot of a committed parent.
- **Chain snapshot:** `OciLayerStore` stores each unpacked layer stack under
  its OCI `ChainId`, so images that share a base share its snapshots.
- **Lease:** protects what you create or touch while your process holds it.
  A crashed process releases its leases automatically.
- **Reference:** a named, durable garbage-collection root, for example
  `myapp/current`.
- **Mount plan:** a description of the mount for a snapshot. You can apply it
  in a `Mauve.Sandbox` mount namespace, or mount it directly as root.

Active snapshots and committed views can open descriptor-pinned mount plans.
A view plan is always read-only. Keep the snapshot or view, lease, store and
plan alive through sandbox execution; pinning does not prevent other owners
from mutating underlying data.

A leased reader of a complete-tree snapshot can also open a regular-file or
directory handle without following links for selective descriptor mounts.
Keep the reader and store alive until those handles are no longer in use.
Delta-tree entry handles are not supported.

`SnapshotReader.VerifyPinnedRoots` checks the committed name, layout and data
root identities within the opened store; its mount-plan overload also compares
the ordered read-only mount roots with the reader's roots. For btrfs subvolume
roots, comparisons also use the subvolume ID because different subvolumes can
share inode and device numbers. This is a point-in-time check, not content
authentication. Path-opened stores also verify the root path without following
symlinks; descriptor-rooted stores use only the retained root descriptor.
`VerifyPinnedEntry` separately compares selected file or directory handles
with their no-link paths on supported complete-tree filesystems. It is
unavailable on btrfs and delta trees, and does not authenticate content.
Callers must still prevent uncoordinated store mutation.

Unreferenced committed snapshots and blobs are a cache. Garbage collection
removes unreachable active snapshots and temporary content, and evicts cached
content in least-recently-used order only to meet the configured
`EvictionPolicy` targets.

## Examples

### Open a store and unpack an image

```csharp
using Mauve.Storage;
using Mauve.Storage.Btrfs;
using Mauve.Storage.Oci;
using Mauve.Storage.Overlay;
using Mauve.Storage.Reflink;

var options = new StorageStoreOptions("/var/lib/myapp/storage")
{
    // Auto picks btrfs, then reflink, then overlay; the choice is recorded and fixed for the store.
    Backend = StorageBackendKind.Auto,
    BackendFactories = [BtrfsBackend.Factory, ReflinkBackend.Factory, OverlayBackend.Factory],
    Eviction = new EvictionPolicy(MinimumFreeBytes: 2L << 30, MaximumStoreBytes: 0),
};

await using var store = await StorageStore.OpenAsync(options, loggerFactory);
await using var lease = await store.AcquireLeaseAsync();

// Stream each layer blob from your registry client; the digest and size are verified.
foreach (var layer in manifestLayers)
{
    await using var content = await registry.OpenBlobAsync(layer.Digest);
    await store.Blobs.IngestAsync(layer.Digest, layer.Size, content, lease);
}

var layers = new OciLayerStore(store);
var image = await layers.UnpackAsync(manifestLayers, new OciUnpackOptions { Policy = OciUnpackPolicy.FullOci }, lease);
await store.References.SetAsync(ReferenceName.Create("myapp/image"), image.SnapshotKey);
```

`UnpackAsync` reuses every chain prefix that already exists, so unpacking a
second image with the same base layers only unpacks the new layers.

### Run a container in a sandbox

```csharp
using Mauve.Sandbox;

await using var container = await layers.CreateContainerAsync(
    SnapshotKey.Create("myapp/run-1"), image.ChainId, new PrepareOptions { QuotaBytes = 1L << 30 }, lease);

var spec = container.GetMountPlan()
    .ApplyTo(SandboxBuilder.Create("/bin/sh", "/bin/sh", "-c", "echo hello > /hello"))
    .AddMount(SandboxMount.Proc())
    .Build();

var sandbox = await launcher.StartAsync(spec);
await using (sandbox)
{
    await sandbox.WaitForExitAsync();
}

// Disposing the container without committing removes it.
```

Root callers can also mount a snapshot directly with
`await using var rootfs = await container.MountAsync("/run/myapp/rootfs");`.

### Commit a container to a layer

```csharp
var result = await layers.CommitAsync(container, new OciCommitOptions { Compression = OciCompression.Zstd }, lease);
// result.Layer is an OCI layer descriptor (media type, digest, size, diff ID) for a blob in store.Blobs;
// result.ChainId names the committed snapshot, which new containers can use as their parent.
```

### Rootless stores

Run without privileges with `Identity = StorageIdentity.Rootless`. The overlay
backend then uses `user.overlay.*` xattrs and the `userxattr` mount option, and
image ownership must be squashed explicitly:

```csharp
var image = await layers.UnpackAsync(manifestLayers, new OciUnpackOptions { Policy = OciUnpackPolicy.FullOciRootless }, lease);
```

Quotas, device nodes, and direct mounts fail closed when rootless; apply the
mount plan in a rootless `Mauve.Sandbox` instead.

#### Mapped rootless stores

`Identity = StorageIdentity.MappedRootless` preserves ownership. The process
must be uid 0 inside a non-initial user namespace whose maps were installed by
`newuidmap`/`newgidmap`; otherwise opening fails. It keeps the rootless
restrictions (`user.overlay.*` xattrs, no devices, no quotas, no direct
mounts) but does not squash ownership, so `FullOci` unpacks and reflink clones
keep nonzero owners and restrictive modes. A normalized fingerprint of the
`uid_map` and `gid_map` is stored in the `ownership-profile` record and is
checked on every open: a changed mapping, a non-mapped identity reopening a
mapped store, and a mapped open of a store without a profile are all rejected.
Use `eng/run-in-mapped-userns.sh` with `MAUVE_STORAGE_MAPPED_TESTS=1` to run
the lane.

### Collect garbage

```csharp
var result = await store.CollectGarbageAsync();
if (!result.TargetsMet)
{
    // Everything left is referenced or leased (MS-STORAGE-0018 is logged).
}
```

## Unpack policies

| Policy | Use |
|---|---|
| `FullOci` (default) | Full OCI fidelity as root: ownership, setuid, devices, FIFOs, allow-listed xattrs |
| `FullOciRootless` | `FullOci` with ownership squashed to the caller and devices rejected |
| `Strict` | Untrusted images: squashed ownership, no set-ID or group/other write bits, no devices, FIFOs, or xattrs, contained symlinks, rejected parent links, hard links only to regular files |

Every policy rejects `..` path components and enforces the resource limits in
`OciLayerLimits`. Writes always resolve inside the snapshot root, so a
symbolic link in a layer can never redirect a write outside it. The layer's
diff ID is verified when it is known.

## Errors

Operations throw `StorageException` with a stable `Code` such as
`MS-STORAGE-0003` (digest mismatch) or `MS-STORAGE-0007` (layer rejected).
Invalid arguments throw `ArgumentException`.
