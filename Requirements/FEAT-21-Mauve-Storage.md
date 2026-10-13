# FEAT-21: Mauve.Storage reusable OCI layer and snapshot storage

## Status

`Mauve.Storage` is **PARTIAL**. The content-addressed blob store, the snapshot
model, named references, leases, mark/sweep garbage collection with LRU
eviction, the overlay, btrfs, and reflink backends, the OCI unpacker with the
full-fidelity and strict policies, gzip and zstd decompression and compression,
commit and diff export, and the diagnostic catalogue are **IMPLEMENTED** and
covered by portable tests. Backend behaviour on real btrfs, XFS, and ext4
project-quota filesystems is covered by the opt-in privileged lane
(`MAUVE_STORAGE_PRIVILEGED_TESTS=1` as root) and rootless operation by the
opt-in rootless lane (`MAUVE_STORAGE_ROOTLESS_TESTS=1`). These lanes are
**PROTECTED/ENVIRONMENT-GATED** and are evidence only where they ran. Appliance
use under QEMU and Azure is **PROTECTED/ENVIRONMENT-GATED**. Lazy
materialization of seekable layers (eStargz, SOCI) is **PLANNED**; the
`IBlobRangeSource` seam exists and requests for lazy materialization fail
closed.

Mauve.Fleet adoption is **IMPLEMENTED** for pull, strict unpack, and
generation roots: Fleet keeps an overlay store at `<ImageRoot>/store`, keeps a
`fleet/image/<digest>` reference per unpacked image, and mounts each generation
root through the root-only `MountedRootFs` (ADR-0020 decision 5). Fleet does
not yet run garbage collection or use per-container quotas, so unpacked images
accumulate; that integration is **PLANNED**.

## Capability

A Fleet-independent .NET library stores OCI blobs by digest, unpacks OCI image
layers into shared, immutable, chain-addressed snapshots, and creates writable
container root filesystems on top of them. It uses one of three backends:
btrfs subvolume snapshots, reflink clones (`FICLONE`), or overlayfs layer
directories. It produces mount plans that `Mauve.Sandbox` applies inside the
sandbox mount namespace, or mounts a root filesystem directly for root callers.
Containers can be committed to new layers and exported as OCI layer blobs.
Space is managed through named references, leases, mark/sweep collection, LRU
eviction to size and free-space targets, and per-container quotas. The store
works as root and rootless, and several processes can share one store.

## Context

Mauve.Fleet flattened every image into one directory per image digest, ignored
ownership and extended attributes, supported only gzip, and had no layer
sharing, eviction, quotas, or commit. The storage code depended on
`Mauve.Fleet` metrics, so it could not be reused. `Mauve.Storage` is a separate
product root that is meant to be extracted, like `Mauve.Sandbox` (FEAT-20).
It depends only on the BCL, `Microsoft.Extensions.Logging.Abstractions`,
`Mauve.Sandbox`, and a pinned, statically linked libzstd. It never depends on a
`Mauve.Fleet*` project
([ADR-0020](../docs/architecture/ADR-0020-reusable-oci-storage.md)). The
registry client, authentication, and image manifest and tag records stay in
`Mauve.Fleet.Oci` (FEAT-07). Mauve.Fleet chooses the strict unpack policy and
the overlay backend on the appliance's ext4 state filesystem (FEAT-09). Its
boot imports blobs from the earlier `<ImageRoot>/blobs` layout once and deletes
the earlier flattened image and overlay trees (FEAT-07-003).

## Requirements

### FEAT-21-001 - Separate product root and dependency direction

`Mauve.Storage`, `Mauve.Storage.Oci`, `Mauve.Storage.Overlay`,
`Mauve.Storage.Btrfs`, `Mauve.Storage.Reflink`, and their tests MUST NOT
reference a `Mauve.Fleet*` project or package and MUST NOT contain `MF-`
diagnostic codes. They MAY reference `Mauve.Sandbox`. `Mauve.Sandbox` MUST NOT
reference `Mauve.Storage*`.

**Acceptance:** repository governance rejects a forbidden reference or code
with `MF-GOV-0009`, and governance self-test fixtures prove each direction.

**Security:** the reusable storage boundary cannot silently acquire Fleet
policy, secrets handling, or diagnostics.

### FEAT-21-002 - Verified content-addressed blob store

`BlobStore` MUST store blobs under their SHA-256 or SHA-512 digest only after
the streamed content matched the expected digest and size. Writes MUST go to a
private temporary file, then `fsync`, an atomic no-replace rename, and a
directory `fsync`. Ingestion MUST be bounded by the expected size and MUST be
cancellable. A blob of unknown digest (commit output) MUST be published under
the digest computed while writing.

**Acceptance:** a digest or size mismatch fails with an `MS-STORAGE` code and
leaves no published or temporary file; concurrent ingestion of the same digest
publishes one blob.

**Security:** unverified or truncated content is never visible under a digest
name.

### FEAT-21-003 - Crash-consistent filesystem metadata and multi-process locking

All store metadata MUST be filesystem structure only (directories, symlinks,
small files, and modification times), without a database or JSON documents.
Every publication MUST be atomic and durable. Processes sharing a store MUST
coordinate with `flock` on `<root>/.lock`: shared for normal operations and
exclusive for collection and migration. Opening a store MUST remove abandoned
temporary entries and MUST fail closed when the recorded backend or format
version does not match.

**Acceptance:** tests interrupt publication at each step and reopen the store;
a mismatched backend record fails with an `MS-STORAGE` code.

**Security:** a crash cannot expose a partial snapshot or blob, and a second
process cannot collect content that another process is using.

### FEAT-21-004 - Backend selection and capability probing

`StorageStore.OpenAsync` MUST select the backend explicitly or, with
`StorageBackendKind.Auto`, choose btrfs, then reflink, then overlay, from the
probed capabilities of the store filesystem. The selected backend and its
capabilities (native snapshots, reflink, quotas, enforced immutability,
rootless) MUST be exposed before use. A request for an unsupported capability
MUST fail closed.

**Acceptance:** probe tests cover every backend and the fallback order; an
explicit backend that the filesystem cannot support fails with an
`MS-STORAGE` code.

**Security:** the store never silently downgrades isolation, immutability, or
quota guarantees.

### FEAT-21-005 - Typed snapshot model

`SnapshotStore` MUST provide prepare (writable), view (read-only), commit,
stat, list, and remove with validated `SnapshotKey` values (`/`-separated
segments of `[A-Za-z0-9._:@+=-]`, at most 200 characters, without empty, `.`,
or `..` segments). A writable snapshot MUST be disposable: disposing an
uncommitted `ActiveSnapshot` removes it. Commit MUST make the snapshot
immutable under a new key. Remove MUST fail while a snapshot has children,
references, or a lease.

**Acceptance:** tests cover each transition, duplicate keys, invalid keys, and
removal of a parent, which fails with an `MS-STORAGE` code.

**Security:** callers cannot address storage paths through keys, and a shared
layer cannot be removed while another container uses it.

### FEAT-21-006 - Layer immutability

With `LayerImmutability.Enforced` (default), committed snapshots MUST be
immutable through the backend's mechanism (read-only btrfs subvolumes,
read-only mounts for views, and overlay lower layers). With
`LayerImmutability.Advisory`, the store MUST report that immutability is not
enforced.

**Acceptance:** privileged tests show that writing to a committed btrfs
snapshot fails; capability tests show the advisory mode is reported.

**Security:** a container cannot modify a layer shared with another container.

### FEAT-21-007 - Overlay backend

The overlay backend MUST store each snapshot as a delta directory with overlay
whiteouts (character device 0:0) and opaque markers (`trusted.overlay.opaque`,
or `user.overlay.opaque` when rootless). It MUST produce a bind mount for a
single read-only layer and an overlay mount with `lowerdir+` parameters,
`upperdir`, and `workdir` otherwise, and add `userxattr` when rootless. Chain
depth MUST be bounded (500 layers).

**Acceptance:** tests check plan contents, whiteout and opaque encoding, and
the depth bound; privileged and rootless lanes mount the plan.

**Security:** the overlay work directory is never shared, and excessive chains
fail with an `MS-STORAGE` code instead of failing during mount.

### FEAT-21-008 - Btrfs backend

The btrfs backend MUST store each snapshot as a subvolume, create children
with `BTRFS_IOC_SNAP_CREATE_V2`, set committed snapshots read-only, delete
subvolumes with `BTRFS_IOC_SNAP_DESTROY`, and apply quotas with qgroups.

**Acceptance:** the privileged lane runs the backend contract tests on a
loopback btrfs filesystem.

**Security:** subvolume operations use descriptors opened beneath the store
root, never caller-supplied paths.

### FEAT-21-009 - Reflink backend

The reflink backend MUST create child snapshots as full trees cloned with
`FICLONE`, preserving ownership, modes, timestamps, extended attributes, and
hard links. It MUST fail closed when the filesystem does not support `FICLONE`
unless `AllowCopyFallback` is set, in which case it copies data.

**Acceptance:** the privileged lane runs the backend contract tests on
loopback XFS (`reflink=1`, without copy fallback) and btrfs; portable tests
show the fail-closed probe on tmpfs.

**Security:** clone walks do not follow symbolic links and stay beneath the
store root.

### FEAT-21-010 - Policy-driven OCI layer unpacking

`OciLayerStore.UnpackAsync` MUST unpack a list of OCI layer descriptors into
committed snapshots addressed by chain ID, reusing existing chain prefixes.
`OciUnpackPolicy.FullOci` (default) MUST preserve ownership (with an optional
ID-map shift), mode bits including set-user-ID, devices, FIFOs, hard links,
symbolic links, timestamps, and allow-listed extended attributes.
`OciUnpackPolicy.Strict` MUST strip set-user-ID and set-group-ID bits, reject
devices and FIFOs, and reject extended attributes. Both MUST apply OCI
whiteout and opaque semantics.

**Acceptance:** tests unpack crafted layers under both policies and compare
the resulting trees, including whiteouts, opaque directories, and hard links.

**Security:** the caller decides how much image-controlled privilege reaches
the filesystem; Mauve.Fleet uses `Strict`.

### FEAT-21-011 - Path containment

Unpacking MUST resolve every tar path beneath the snapshot root with
`openat2(RESOLVE_IN_ROOT | RESOLVE_NO_MAGICLINKS)` semantics and MUST reject
absolute or parent-escaping names, hard links to entries outside the layer
chain, and, under `Strict`, symbolic links whose target escapes the root
except configured runtime mount prefixes. Entry count, name length, path
depth, per-file size, and total size MUST be bounded by `OciLayerLimits`.

**Acceptance:** tests reject path traversal, symlink and hard-link escapes,
and every limit with an `MS-STORAGE` code.

**Security:** a malicious layer cannot write outside its snapshot.

### FEAT-21-012 - Compression and diff ID verification

The unpacker MUST support uncompressed, gzip, and zstd layers (OCI and Docker
media types) and treat eStargz and SOCI layers as plain gzip or zstd. When a
diff ID is supplied and `VerifyDiffId` is set, the uncompressed digest MUST
match before the snapshot is committed. zstd MUST use the pinned, statically
linked libzstd with a bounded window.

**Acceptance:** tests unpack each compression and reject a diff ID mismatch,
an unknown media type, and an oversized zstd window.

**Security:** a layer whose content does not match the image configuration is
never committed.

### FEAT-21-013 - Commit and diff export

`OciLayerStore.CommitAsync` MUST compute the difference between a container
and its parent, store it as a committed snapshot, and write an OCI layer blob
(gzip or zstd) to the blob store, returning its digest, diff ID, size, and
media type. `ExportDiffAsync` MUST stream the same tar to a caller stream.
Deleted entries MUST be exported as OCI whiteouts.

**Acceptance:** round-trip tests commit, export, and unpack the result and
compare trees on every backend.

**Security:** export does not follow symbolic links and never includes paths
outside the snapshot.

### FEAT-21-014 - References, leases, and garbage collection

`ReferenceStore` MUST maintain named roots for snapshots and blobs. A `Lease`
MUST protect resources while its owning process holds it; a crashed process
releases its leases. `CollectGarbageAsync` MUST mark everything reachable
from references, leases, and snapshot parents, sweep unreachable active
snapshots and temporary content, and evict unreferenced committed snapshots
and blobs in least-recently-used order until `EvictionPolicy` targets are met.

**Acceptance:** tests cover reachability through parents, leases held by a
second process, crash release, LRU order, and size and free-space targets.

**Security:** collection never removes content reachable from a reference or
a live lease.

### FEAT-21-015 - Per-container quotas

`PrepareOptions.Quota` MUST limit the bytes written to a writable snapshot
using ext4 or XFS project quotas, or btrfs qgroups. A quota request on a
filesystem without quota support MUST fail closed.

**Acceptance:** the privileged lane observes `EDQUOT` beyond the limit on
ext4 (`project,quota`), XFS, and btrfs; portable tests check the fail-closed
code.

**Security:** one container cannot exhaust the shared store.

### FEAT-21-016 - Rootless operation

With `StorageIdentity.Rootless`, the store MUST operate without host
privileges. Because `Mauve.Sandbox` rootless mode maps a single ID (container
root to the caller), image ownership MUST be rejected unless the unpack
policy selects `OwnershipMode.Squash`, which records every entry as owned by
the caller (container root). Device nodes other than overlay whiteouts,
`trusted.*` extended attributes, quotas, and convenience mounts MUST fail
closed. Overlay snapshots MUST use `user.overlay.*` markers and the
`userxattr` mount option. Subordinate-ID maps (`newuidmap`) are **PLANNED**.

**Acceptance:** the rootless lane unpacks a layer with foreign ownership under
`Squash` and with a whiteout, rejects it without `Squash`, commits, and
applies the mount plan in a rootless sandbox.

**Security:** rootless storage never needs host privileges and never
silently drops ownership: squashing is an explicit caller choice.

### FEAT-21-017 - Mount plans and convenience mounts

`ActiveSnapshot` and views MUST produce a `MountPlan` that `Mauve.Sandbox`
applies with the new mount API in the sandbox mount namespace, with
`nosuid` and `nodev` by default. `MountAsync` MUST mount the plan at a target
for root callers and return a disposable `MountedRootFs` that unmounts it.

**Acceptance:** tests check plan contents; the privileged lane mounts and
unmounts a container root.

**Security:** mounts default to `nosuid,nodev`, and unmounting is tied to
the handle's lifetime.

### FEAT-21-018 - Diagnostics and logging

Every visible storage error MUST carry a documented `MS-STORAGE-NNNN` code
from `src/Mauve.Storage/StorageErrorCodes.cs` and be raised as
`StorageException`. Logging MUST use source-generated `LoggerMessage`
methods.

**Acceptance:** the governance catalogue check and catalogue tests cover
every code.

**Security:** diagnostics do not include file contents or credentials.

### FEAT-21-019 - Lazy materialization seam

`IBlobRangeSource` MUST define range reads for seekable layers. Requesting
lazy materialization MUST fail with an `MS-STORAGE` not-supported code until
a FUSE-based implementation exists.

**Acceptance:** a test requests lazy materialization and observes the code.

**Security:** no partially materialized layer is ever mounted.

### FEAT-21-020 - Bounded streaming and performance evidence

Unpack, clone, and commit MUST stream with bounded, pooled buffers and record
allocation and throughput evidence against
`tests/Mauve.Storage.Tests/performance-baseline.json`.

**Acceptance:** `PerformanceTests` record unpack, clone, and commit and write
`artifacts/perf/mauve-storage-<arch>.json`.

**Security:** bounded buffers prevent memory exhaustion from crafted layers.

## Metrics Impact

**Instruments:** meter `Mauve.Storage`:
`mauve.storage.blob.ingested` (counter, `By`),
`mauve.storage.layer.unpacks` (counter, `{layer}`),
`mauve.storage.layer.unpack.duration` (histogram, `s`),
`mauve.storage.gc.reclaimed` (counter, `By`).

**Type / unit / tags / cardinality:** `mauve.storage.layer.unpacks` has one
tag, `outcome`, whose values are `unpacked`, `reused`, or an `MS-STORAGE-NNNN`
code (bounded by the catalogue). `mauve.storage.gc.reclaimed` has one tag,
`kind`, whose values are `blob` or `snapshot`. The other instruments are
untagged.

**Emission points:** `BlobStore` records bytes on publication;
`OciLayerStore` records one unpack outcome per layer and the duration of each
unpacked layer; `StorageStore.CollectGarbageAsync` records reclaimed bytes.

**Continuous state:** none; no observable gauges are registered.

**Privacy / security / performance:** no path, digest, key, or reference name
is used as a tag; one increment per blob, layer, or collection.

**Dashboards / alerts:** none defined yet; consumers MAY alert on
non-`unpacked`/`reused` outcomes. Mauve.Fleet keeps its own
`mauve.fleet.oci.*` instruments (`docs/metrics.md`).

**Metric tests:** `MetricsTests` listen to the `Mauve.Storage` meter and check
the unpack outcome, the ingested bytes, and the reclaimed bytes.

## Verification

Portable tests in `tests/Mauve.Storage.Tests` cover keys and digests, the blob
store, concurrent ingest of one digest from separate store instances, cancelled
ingest, crash recovery of interrupted publications, crashed snapshots, and dead
leases, unknown backend records, Auto backend order and fail-closed explicit
selection, locking, references, leases held by another process (a `flock`
child) or released by its death, LRU eviction order across blobs and
snapshots, free-space and size targets, the store eviction default, the
snapshot model on the overlay and (with copy fallback) reflink backends, the
overlay chain-depth limit, the unpack policies (extended attribute allow-list
and drop mode, full fidelity versus `Strict`, ID shift range), compression
including the zstd window limit, containment limits, commit and export round
trips, and the diagnostic catalogue. The privileged lane runs with
`MAUVE_STORAGE_PRIVILEGED_TESTS=1` as root and creates loopback btrfs, ext4
(`project,quota`), and XFS (`reflink=1`, `prjquota`) filesystems. It runs the
shared diff, commit, and export contracts on btrfs, btrfs `Advisory`
immutability, Auto selection per filesystem, on-disk ID shifting, quota
enforcement and usage reporting, a mounted maximum-depth overlay chain, and
full-fidelity mounts. The rootless lane runs with
`MAUVE_STORAGE_ROOTLESS_TESTS=1` on a host that permits unprivileged user
namespaces. Gated tests declare their lane with
`FeatureFact(..., Requires = StorageTestLane.X)`; when a lane's requirement is
not met, xUnit reports the test as **skipped**, so a skipped lane is never
counted as a pass. `PerformanceTests` record unpack, clone, and commit
evidence (FEAT-21-020, under the FEAT-11-011 performance gate); they require
`StorageTestLane.OptimizedBuild` and are skipped in non-optimized (Debug)
builds, whose allocations do not represent the pinned Release baselines.
Mauve.Fleet
integration (pull, strict unpack, `verify-oci`, generation mounts, and legacy
migration) is covered by `tests/Mauve.Fleet.Tests` and
`tests/Mauve.Fleet.Appliance.Tests`; appliance QEMU and Azure
lanes are environment-gated and are not evidence unless they ran.

## Diagrams

### Placement

```mermaid
flowchart LR
    FLEET["Mauve.Fleet.Oci / Mauve.Fleet.Kernel"] --> OCI["Mauve.Storage.Oci<br/>OciLayerStore"]
    OCI --> CORE["Mauve.Storage<br/>StorageStore / BlobStore / SnapshotStore"]
    CORE --> OVL["Mauve.Storage.Overlay"]
    CORE --> BTRFS["Mauve.Storage.Btrfs"]
    CORE --> REFLINK["Mauve.Storage.Reflink"]
    CORE -->|"MountPlan, file operations"| SANDBOX["Mauve.Sandbox"]
    OCI -->|"static"| ZSTD["libzstd (pinned)"]
    CORE -.->|"no reference"| NOFLEET["Mauve.Fleet* packages"]
    SANDBOX -.->|"no reference"| CORE
```

### Unpack and run sequence

```mermaid
sequenceDiagram
    participant C as Caller
    participant O as OciLayerStore
    participant S as StorageStore
    participant B as Backend
    participant X as Mauve.Sandbox
    C->>S: AcquireLeaseAsync
    C->>O: UnpackAsync(layers, policy, lease)
    loop each layer not present by chain ID
        O->>S: Blobs.OpenReadAsync(digest)
        O->>B: Prepare(parent chain)
        O->>B: write entries (contained, policy-checked)
        O->>O: verify diff ID
        O->>B: Commit(chain ID)
    end
    C->>O: CreateContainerAsync(key, top chain ID, quota)
    O->>B: Prepare(key, parent)
    C->>X: WithRootFileSystemMount(MountPlan)
    X-->>C: sandboxed process
    C->>S: References / lease release, CollectGarbageAsync
```
