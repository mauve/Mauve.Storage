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
`fleet/image-v2/<digest>` reference per unpacked image, and mounts each generation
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
version does not match. When `StorageStoreOptions.ExclusiveProcessAccess` is
enabled, the root MUST be owner-only and the store MUST acquire an exclusive
`flock` on `<root>/.exclusive.lock` that it retains until disposal. A second
open MUST fail with `MS-STORAGE-0001` while that lock is held. The default
continues to permit multiple processes to share a store.

Snapshot name lookups MUST wait for backend commit, name-directory synchronization
or rollback. Commit MUST check key collisions before changing the backend and
MUST restore the active tree and metadata if backend commit or publication fails.
If rollback cannot be verified, the handle MUST retain the snapshot
on disposal and report `MS-STORAGE-0010` with uncertain publication, rather
than remove backing data under a possibly published name. A verified rollback
invalidates the original handle; disposing it removes an owned active snapshot
but preserves one that was previously released. The returned commit size MUST
come from the pre-publication measurement, without a post-publication read.

**Acceptance:** tests interrupt publication at each step and reopen the store;
a mismatched backend record fails with an `MS-STORAGE` code. Exclusive mode
rejects a root accessible by group or other users and rejects a second store
open until the first store is disposed. Injected pre-publication and post-rename
failures exercise rollback, uncertain rollback retention and released-snapshot
ownership on reflink and overlay; privileged btrfs tests verify a released
snapshot is writable after failed commits and key collisions. Concurrent stat,
list, diff and active lookups wait for the publication boundary.

**Security:** a crash cannot expose a partial snapshot or blob, and a second
process cannot collect content that another process is using. Exclusive mode
limits access to the owner and one cooperating process; it does not prevent
the owner from directly modifying store files outside Mauve.Storage.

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
removal of a parent, which fails with an `MS-STORAGE` code. Parent resolution
and installation of the child's parent link are serialized with removal.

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
the depth bound; privileged and rootless lanes mount the plan. Test-store
cleanup does not traverse directory symlinks, including overlay parent links,
or change files outside its owned test tree.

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

Chain reuse MUST require a durable provenance digest covering the unpack
policy, including ownership mode and ID shift, and limits, diff-ID verification setting, ordered parent provenance,
and each layer's compressed descriptor and expected diff ID. It MUST NOT
reuse legacy snapshots without provenance or snapshots created under another
policy or descriptor sequence. Because chain keys remain keyed by OCI chain
ID, an incompatible existing key fails closed rather than replacing that
snapshot; operators must remove it only after releasing its references and
leases or use a fresh store. A container committed without verified unpack
provenance MUST NOT be reused as though it had that provenance.
Every successfully returned chain snapshot and its layer blob MUST be added
to the caller's lease, including when a chain is reused. A missing blob or a
blob whose size differs from its descriptor MUST fail with an `MS-STORAGE`
code rather than return a cached chain.

**Acceptance:** tests unpack crafted layers under both policies and compare
the resulting trees, including whiteouts, opaque directories, and hard links.
Cache regression tests cover policy and limit changes, forged diff IDs and
legacy snapshots without provenance. Mapped reflink and overlay tests reject
a chain created under the squashed policy when ownership-preserving unpack is
requested. Lease tests exercise garbage collection
while cached layers are held and after release, and reject missing or
wrong-sized blobs.

**Security:** the caller decides how much image-controlled privilege reaches
the filesystem; Mauve.Fleet uses `Strict`. Leases prevent coordinated
collection, not hostile modification of store contents.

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
New unpacking MUST hash the compressed bytes as they are read, including any
remaining bytes after decompression, and MUST match the descriptor's digest
and size before committing the snapshot, even for an existing stored blob and
when diff-ID verification is disabled.
Reuse MUST NOT treat a different compressed descriptor as proof of the supplied
diff ID.

**Acceptance:** tests unpack each compression and reject a diff ID mismatch,
an unknown media type, an oversized zstd window, and same-sized stored blob
tampering with SHA-256 and SHA-512 descriptors.

**Security:** a newly unpacked layer whose consumed blob does not match its
descriptor or whose content fails requested diff-ID verification is never
committed. Cached snapshots still require a separately trusted store.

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
Acquiring protection or publishing a reference for an existing snapshot is
serialized with explicit removal; cancellation while waiting cannot add
protection or publish the reference.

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
`userxattr` mount option.

With `StorageIdentity.MappedRootless` the process MUST be uid 0 inside a
non-initial user namespace whose maps were installed by `newuidmap`/`newgidmap`
(otherwise opening fails), the rootless restrictions above still apply, and
ownership MUST be preserved (no `Squash` requirement) through unpack, snapshot
writes, reflink clones, committed snapshot diffs and layer export. A normalized fingerprint of `uid_map` and `gid_map`
MUST be persisted in the `ownership-profile` record and checked on every open:
a different mapping, a non-mapped identity reopening a mapped store, and a
mapped open of a store without a profile MUST fail.

**Acceptance:** the rootless lane unpacks a layer with foreign ownership under
`Squash` and with a whiteout, rejects it without `Squash`, commits, and
applies the mount plan in a rootless sandbox. The mapped lane
(`MAUVE_STORAGE_MAPPED_TESTS=1` under `eng/run-in-mapped-userns.sh`) unpacks and
clones nonzero owners with mode-0600 files, and rejects reopening a mapped
store under another identity. It checks content, mode and logical ownership
after commit, read and export, then removes the snapshot. A non-root test
rejects the mapped identity outside a user namespace root.

**Security:** rootless storage never needs host privileges and never
silently drops ownership: squashing is an explicit caller choice, and a mapped
store cannot be reinterpreted under a different mapping.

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

### FEAT-21-021 - Contained single-tree read primitives

The internal single-tree reader MUST resolve normalized relative paths beneath
a pinned root descriptor, anchor symbolic links inside that root, reject magic
links and mount crossings, and return final symbolic-link metadata without
following it. File reads MUST pin a regular file before opening it for content,
enforce a caller-supplied limit no greater than 16 MiB, and reject changed or
unverifiable file identity and metadata. Directory enumeration MUST return
sorted valid UTF-8 names, enforce a caller-supplied limit no greater than
100,000 entries, and reject changed or unverifiable directory metadata.
This primitive alone does not provide overlay merging or an immutable snapshot
lifetime.

**Acceptance:** portable tests exercise contained and escaping symbolic links,
loops, malformed paths, FIFOs, file-size limits, mutation and replacement after
the entry is pinned, and bounded, sorted directory enumeration and mutation.
The privileged Linux lane exercises an ext4 mount crossing. Full-tree snapshot
integration is covered separately by FEAT-21-022.

**Security:** opening a tree entry cannot escape the pinned root, open a
special file for content, or return an oversized or unverifiable read.

### FEAT-21-022 - Leased full-tree snapshot reader

The store MUST provide a bounded reader for an existing committed snapshot
only when its backend represents a complete tree and reports enforced
immutability. The reader MUST hold its own lease, use the contained tree
primitives, serialize reads with disposal, and release the lease on disposal or
failed opening. Active, absent and advisory-immutability snapshots MUST fail
closed. The caller MUST keep the store open for the reader lifetime. Delta-tree
semantics are specified separately by FEAT-21-023; Build integration remains
separate work.

**Acceptance:** portable tests cover inherited and deleted content, symlink
containment, bounds, missing paths, independent lease lifetime, disposal,
unsupported backend and cancellation without leaked leases.

**Security:** uncommitted or mutable trees cannot be presented as immutable
snapshots; paths cannot escape to host data and removal cannot invalidate a
leased reader.

### FEAT-21-023 - Leased overlay snapshot reader

The committed snapshot reader MUST support enforced-immutability delta-tree
backends by resolving every path against the merged chain. It MUST honor
whiteouts, opaque directories and non-directory masks; resolve absolute and
relative links within the merged root with at most 40 traversals; and enumerate
only visible names in ordinal order. Layer lookups and directory enumeration
MUST share a 100,000-operation bound per call. Unsupported opaque attribute
values and unverifiable directory metadata MUST fail closed. It MUST retain the
same independent lease and bounded read rules as FEAT-21-022.

**Acceptance:** portable storage contracts exercise inherited and overridden
entries, whiteouts, opacity, masks, cross-layer links, loops, containment,
listing bounds, unsupported opaque values, lease lifetime and removal.
An isolated privileged Linux test cross-checks changed and whiteouted entries
against a real overlay mount.

**Security:** a lower hidden entry or host path cannot become visible through a
merged lookup; opaque metadata is read from a pinned verified directory rather
than by an uncontained path.

### FEAT-21-024 - Descriptor-pinned snapshot mount plans

An active snapshot or committed view MAY open a disposable mount plan that
pins its directories relative to the opened store. A full-tree plan pins its
data directory. An active overlay plan with at least one ancestor pins the
ordered `lowerdir+`, upper and work directories; a committed overlay view pins
all ordered `lowerdir+` directories without upper or work directories. Both
use descriptor-valued sandbox filesystem parameters. A view plan MUST always
be read-only even when the caller requests otherwise. The plan MUST preserve
mount restrictions, reject unsupported,
incomplete or inconsistent parameters and reject plans requiring more than
60 directory descriptors. Legacy pathname-only `lowerdir` plans fail closed.
Disposal closes the plan's descriptors and subsequent plan use fails. The
caller MUST keep the snapshot or view, its lease and the store alive until
the sandbox has finished and MUST prevent concurrent writes by other owners.

**Acceptance:** Storage component tests cover full-tree options and disposal,
active and committed-view overlay plan construction, malformed or unsupported
options, missing inputs and descriptor bounds. Descriptor-rooted store tests
also check the committed view cannot expose pathname plans. A mapped-user-
namespace sandbox mounts a committed overlay view and verifies its merged
content, whiteout and read-only restriction. The Build
Privileged CLI lane runs an active two-lower-layer overlay sandbox after
replacing the store pathname and checks staged workspace restrictions, build
content and command-failure atomicity.

**Security:** A replaced store pathname cannot redirect these pinned mount
inputs. This does not freeze underlying contents, validate store ownership,
protect other pathname-based storage operations or authorize production Local.
Filesystem descriptor mounting requires the launcher privilege and kernel
support; unsupported use fails instead of falling back to pathnames.

### FEAT-21-025 - Descriptor-rooted store opening

The store MAY be opened from a caller-owned directory descriptor. It MUST
open and retain its own directory descriptor before initializing the store
and apply the existing owner, permission, filesystem and backend checks to
that directory. The supplied path in the options is a diagnostic and mount-plan
label only, not authority to open or initialize storage. Closing the caller's
descriptor MUST NOT close the store. A non-directory or unusable descriptor
MUST fail with `MS-STORAGE-0001` before modifying the named path.

For a descriptor-rooted store, pathname-only snapshot mount plans and
convenience mounts MUST fail with `MS-STORAGE-0002`. A pinned active snapshot
or committed view plan MAY be used to configure descriptor-valued sandbox mounts, but MUST NOT
expose its internal pathname plan; accessing that property throws an
`InvalidOperationException`. The caller MUST establish and maintain
ownership, trust and lifetime of store contents and a trusted procfs, and
prevent concurrent untrusted same-user mutation. Checkout authorization,
production Local admission and immutable-content verification remain outside
this requirement.

The pinned plan MUST expose its mount restrictions without exposing pathname
inputs, so a caller can validate its security policy before mounting. Reading
the restrictions after disposal MUST fail.

**Acceptance:** component tests replace the option pathname before opening,
close the caller handle, ingest and verify a blob through the retained store,
and verify that pathname-based mount plans fail while pinned sandbox mounting
remains available. Tests verify writable and read-only restrictions and reject
reading them after disposal. A non-directory descriptor fails without
modifying the named directory.

**Security:** A replaced option pathname cannot redirect store initialization
or descriptor-rooted operations. Invalid handles cannot fall back to opening a
path. This contract does not freeze store contents, validate checkout markers,
or protect callers that use pathname operations independently.

### FEAT-21-026 - No-link streamed full-tree file reads

A leased reader for a complete-tree snapshot MAY copy a regular file to a
caller-owned stream without following any source symlinks or crossing mounts.
The reader MUST pin the source before opening it for content, verify that the
descriptor directory is procfs, and compare the file identity and metadata
before and after the copy. The caller-supplied byte bound MUST be between
zero and 32 GiB; the copy MUST use a bounded buffer and check cancellation
between synchronous reads and writes. Delta-tree snapshots MUST reject this
operation with `MS-STORAGE-0002`. While a copy is in progress, concurrent or
reentrant reader operations and disposal MUST fail rather than invalidate the
lease or deadlock on the destination stream. The destination remains open.

**Acceptance:** Storage component tests cover regular-file output, files
larger than the existing 16 MiB buffered-read limit, missing paths, invalid
bounds, symlink leaves and parents, FIFOs, replacement and mutation, rejected
non-procfs descriptor directories, cancellation before and during a copy,
independent lease lifetime, reentrant and concurrent calls, and rejection of
delta trees.

**Security:** A source link, special file or mount crossing cannot redirect
the copy or cause it to open a blocking special file. Failure, cancellation,
or a destination error may leave partial data in the caller's stream; the
caller MUST stage and discard it and MUST NOT publish it. A synchronous
destination write cannot be interrupted while blocked. This operation does not
authenticate store contents against concurrent same-user mutation and does not
implement directory export, staging, publication or production Local wiring.

### FEAT-21-027 - No-link full-tree metadata and directory listing

A leased reader for a complete-tree snapshot MAY inspect final-entry metadata
or list a directory without following any source symlinks or crossing mounts.
Final symlink metadata is returned without following the link. Directory
listing MUST pin and verify the directory, reopen it through a verified procfs
descriptor directory, return sorted valid names and enforce the existing
100,000-entry maximum. It MUST reject changed or unverifiable metadata.
Delta-tree snapshots MUST reject both operations with `MS-STORAGE-0002`.

**Acceptance:** Storage component tests cover regular and missing entries,
final symlinks, intermediate and directory symlinks, listing order and bounds,
directory mutation, a non-procfs descriptor directory and delta-tree rejection.

**Security:** A source symlink or mount crossing cannot redirect traversal
outside the snapshot. Listing establishes a bounded observation, not an
immutable tree or authorization to trust later reads under concurrent
untrusted mutation. Recursive export and destination publication remain
separate work.

### FEAT-21-028 - No-link merged snapshot file access

A leased reader MAY inspect final-entry metadata and stream a regular file
from the visible merged snapshot without following symbolic links in parent
components or crossing mounts. Final symlink metadata is returned without
following it, but a symlink or special file MUST NOT be copied. Overlay
whiteouts, opaque directories and non-directory masks MUST hide lower entries.
The reader MUST bound lookup work, check the selected file metadata again
before copying, and apply the bounds, procfs verification, lease lifetime,
cancellation and non-reentrancy rules of FEAT-21-026. The existing full-tree
methods retain their documented delta-tree rejection.
The reader MAY instead pass a non-seekable bounded stream to a synchronous
consumer. It MUST require complete consumption and verify the pinned file
metadata after the callback returns; cancellation and errors leave partial
destination cleanup to the caller.

**Acceptance:** Storage component tests exercise inherited and overridden
files, whiteouts, opaque directories, final and intermediate links, bounds,
cancellation before and during consumption, incomplete consumption, lease and
disposal behavior, reentrancy, and replacement after layer selection without
writing replacement bytes.

**Security:** A hidden lower entry or source symlink cannot be copied as a
visible file. A changed selected file fails before copying. The caller must
discard partial output on failure and protect the store from concurrent
untrusted same-user mutation; the operation does not authorize cache hits or
destination publication.

### FEAT-21-029 - No-link merged snapshot directory listing

A leased reader MAY list immediate names from a merged snapshot directory
without following any symbolic link or crossing mounts. It MUST return
ordinally sorted visible names, honor overlay whiteouts, opaque directories
and masks, enforce the caller's entry bound and the existing lookup-work
bound, and apply FEAT-21-027's pinned directory and procfs checks.
The existing full-tree listing method MUST continue to reject delta trees.

**Acceptance:** Storage component tests list inherited and upper entries,
exclude whiteouts and opaque-hidden entries, reject final and intermediate
links and missing paths, enforce the entry limit, and verify lease and disposal
behavior and the existing delta-tree rejection.

**Security:** A link or mount cannot redirect listing outside the snapshot.
Listing is a bounded observation, not a guarantee against concurrent untrusted
store mutation or an authorization to publish exports.

### FEAT-21-030 - Single-victim snapshot-only LRU eviction

The store MAY remove at most one least-recently-used eligible committed
snapshot under its exclusive store lock. A candidate MUST NOT be a parent,
referenced or protected by a live lease. Blob content MUST NOT be removed.
The operation MUST reject missing or malformed candidate last-use metadata,
invalid snapshot names, parent metadata or references before deletion. It
MUST propagate backend deletion errors rather than report success. The
returned key identifies the removed snapshot; null means none is eligible.
Ties are resolved by ordinal snapshot key.
The inventory scan MUST count at most 100,000 directory entries across
snapshot names, snapshot directories, references, lease directories and their
entries. Exceeding that limit fails with `MS-STORAGE-0008` before deletion.

The caller MUST prevent uncoordinated store mutation and MAY query actual
filesystem free space after each successful deletion. This operation does not
implement a free-space target, hysteresis, btrfs deletion synchronization or
Build's production Local policy. A failure after the committed name is unlinked
can leave an orphan for later recovery.

**Acceptance:** portable storage tests exercise LRU order, parent, reference
and lease protection, blob preservation, missing last-use metadata, malformed
references, inventory limits including live leases, and cancellation without
deletion. Backend failure injection, cross-process races and btrfs space
reclamation remain validation gaps.

**Security:** A live, referenced or parent snapshot is not selected. Unknown
candidate last-use metadata is not treated as oldest; malformed inventory fails
closed. The caller must trust store contents and exclude uncoordinated mutation.

### FEAT-21-031 - No-link full-tree entry handles

A leased complete-tree snapshot reader MAY return caller-owned descriptors for
a regular file or directory beneath its pinned root. The path MUST be
normalized and contained, with no symbolic-link traversal or mount crossing;
the final entry MUST have the requested type. Delta-tree snapshots MUST fail
explicitly. The reader and store MUST remain alive while descriptors are in
use; the reader's lease protects the snapshot.

**Acceptance:** Storage tests open file and directory handles, verify their
contents, reject links, traversal, missing entries, wrong types and delta trees,
and verify lease and disposal behavior. A mapped sandbox mounts selected
handles read-only without exposing an unselected sibling.

**Security:** A selected descriptor cannot escape the snapshot or be
redirected by replacing its source pathname. It does not guard against
concurrent mutation of the underlying storage; callers must retain the
store's single-user trust boundary.

### FEAT-21-032 - Committed reader root identity checks

A leased committed snapshot reader MAY verify that its committed name, the
store's snapshot and committed-name directories, its overlay ancestor chain,
and each retained data-root descriptor still match their no-link,
descriptor-relative paths in the opened store. A missing, replaced,
unresolvable or inconsistent entry MUST fail with `MS-STORAGE-0007`. The
check MAY also compare the ordered data-root handles of a read-only pinned
mount plan with those of the reader, rejecting mismatches with
`MS-STORAGE-0007`. The check MUST honor cancellation and reject use after
disposal or during a reader's streamed copy. Identity comparisons MUST use
the inode and filesystem device (`stx_dev_*`) fields, not the special-device
(`stx_rdev_*`) fields. If the inode identity is unavailable, comparison MUST
fail closed. The btrfs backend MUST fail with `MS-STORAGE-0007` when two
distinct subvolume roots have the same root inode; it MUST compare their
subvolume IDs rather than relying on inode and filesystem device numbers
alone.

**Acceptance:** Storage component tests replace full-tree and overlay data
roots, the committed name and store layout directories, including symlink
replacements, remove an overlay parent link, and verify recovery after
restoring each entry. They compare matching and mismatching mount plans and
cover cancellation, reentrancy and disposal. A privileged cross-filesystem
case verifies that distinct ext4 and btrfs roots with the same inode but different
filesystem-device numbers are rejected as mismatching mount plans, including
btrfs roots with equal subvolume IDs on separate filesystems. A privileged
btrfs case verifies distinct subvolume roots can share inode and filesystem
device values, exercises an equal-filesystem-device identity with distinct
subvolume IDs, rejects a substituted root and mismatching mount plan, and
succeeds again after restoration.

**Security:** This point-in-time comparison does not authenticate snapshot
content, validate individually selected entry handles, or prevent subsequent
or concurrent mutation. Path-opened root validation is specified by
FEAT-21-033. Callers MUST protect the store contents and separately establish
any required selected-entry identity guarantees.

### FEAT-21-033 - Path-opened store root identity checks

When verifying a committed reader from a path-opened store, Mauve.Storage MUST
reopen the canonical store-root path without following symbolic links and
compare it with the retained root descriptor using backend-aware identity. A
missing, replaced, or symlinked root MUST fail with `MS-STORAGE-0007`.
Descriptor-rooted stores MUST NOT treat `StorageStore.RootPath` as authority;
their operations remain rooted at the retained descriptor.

**Acceptance:** Storage component tests replace a path-opened store root with
another directory and a symlink, assert reader verification fails while
descriptor-rooted reads remain available, and assert verification succeeds
after restoring the original root. A descriptor-rooted store whose label is a
symlink continues to verify through its retained root.

**Security:** Reopening is a point-in-time no-link identity check. It does not
freeze ancestors or prevent replacement after verification; callers MUST
retain descriptor-rooted operations and protect against uncoordinated
same-user mutation.

### FEAT-21-034 - Selected entry pin verification

A complete-tree snapshot reader MAY verify that a retained regular-file or
directory handle matches its no-link snapshot path. The check MUST compare
filesystem and inode identity and metadata, reopen the path after comparison,
and reject missing, replaced, wrong-type or linked entries with
`MS-STORAGE-0007`. It MUST honor cancellation and reject use after disposal.
Delta trees and btrfs filesystems MUST report this verification unavailable:
distinct btrfs subvolumes can contain entries with identical inode and device
numbers. Callers MUST use an independently verified alternative on those
filesystems rather than relying on these identifiers.

**Acceptance:** Storage component tests verify matching file and directory
handles, reject substitutions and symbolic links, and succeed after restoring
the originals. They cover cancellation and disposal. Privileged btrfs tests
show that entry-pin verification is unavailable for both btrfs and reflink
backends on a btrfs filesystem.

**Security:** A successful check is a point-in-time comparison, not content
authentication. It cannot detect replacement before the first pin, replacement
after verification, or writes through a retained descriptor; callers MUST
prevent uncoordinated store mutation and retain the reader and handles.

## Metrics Impact

**Instruments:** `mauve.storage.blob.ingested`, `mauve.storage.layer.unpacks`, `mauve.storage.layer.unpack.duration`, `mauve.storage.gc.reclaimed`

**Tags:** All instruments belong to the
`Mauve.Storage` meter. Ingested and reclaimed bytes are counters in `By`,
unpacks are a counter in `{layer}`, and unpack duration is a histogram in `s`.
`mauve.storage.layer.unpacks` has one
tag, `outcome`, whose values are `unpacked`, `reused`, or an `MS-STORAGE-NNNN`
code (bounded by the catalogue). `mauve.storage.gc.reclaimed` has one tag,
`kind`, whose values are `blob` or `snapshot`. The other instruments are
untagged.

**Emission points:** `BlobStore` records bytes on publication;
`OciLayerStore` records one unpack outcome per layer and the duration of each
unpacked layer; `StorageStore.CollectGarbageAsync` records reclaimed bytes.
The single-victim snapshot-only operation does not estimate reclaimed bytes
and does not emit a reclamation metric.

**Continuous state:** none; no observable gauges are registered.

**Privacy:** no path, digest, key, or reference name
is used as a tag; one increment per blob, layer, or collection.

**Dashboards:** none defined yet; consumers MAY alert on
non-`unpacked`/`reused` outcomes. Mauve.Fleet keeps its own
`mauve.fleet.oci.*` instruments (`docs/metrics.md`).

**Tests:** `MetricsTests` listen to the `Mauve.Storage` meter and check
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
`ContainedTreeReaderTests` exercise the internal single-tree primitives of
FEAT-21-021; `SnapshotReaderTests` exercise the full-tree reader of
FEAT-21-022 and FEAT-21-023. `ContainedTreeReaderTests` and
`SnapshotReaderTests` cover the bounded no-link copy of FEAT-21-026.
They also cover the no-link inspection of FEAT-21-027.
`SnapshotReaderTests` cover merged no-link listing under FEAT-21-029.
`PinnedSnapshotMountPlanTests` exercise
FEAT-21-024 plan validation and ownership; the separate Mauve.Build Privileged
CLI tests exercise real overlay sandbox mounts. Component contracts alone are
not Mauve.Build E2E evidence.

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
