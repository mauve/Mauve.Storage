# Mauve.Storage

`Mauve.Storage` is a .NET library that stores OCI image content for isolated
processes. It keeps blobs by digest, unpacks image layers into shared read-only
snapshots, and creates writable container root filesystems on top of them.
Containers can be committed back into new layers and OCI layer blobs.

The requirements are in
[FEAT-21](../../Requirements/FEAT-21-Mauve-Storage.md). The design decisions
are in
[ADR-0020](../../docs/architecture/ADR-0020-reusable-oci-storage.md).
Diagnostic codes use the `MS-STORAGE-NNNN` prefix and are listed in
[ERROR_CODES.md](../../docs/ERROR_CODES.md).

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
and a pinned, statically linked libzstd. They never depend on `Mauve.Fleet`
(governance check `MF-GOV-0009`).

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
