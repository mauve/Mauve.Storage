# ADR-0020: Reusable Mauve.Storage for OCI layers and snapshots

**Status:** Accepted

> This ADR was written in Mauve.Fleet and moved with `Mauve.Storage` into its own
> repository. References to Fleet describe its original consumer; Fleet-side
> adoption is tracked in the Mauve.Fleet repository.

## Context

Mauve.Fleet unpacked every image into one flattened directory per image digest
(`OciLayerMaterializer`), kept blobs in an ad hoc staging store
(`DigestStagingStore`), and created a per-generation overlay in
`KernelWorkloadRuntime`. Layers were not shared, ownership and extended
attributes were dropped, only gzip was supported, nothing was evicted, there
were no quotas, and a container could not be committed. Both storage types
depended on `Mauve.Fleet` metrics. Sandboxed workloads outside Fleet need the
same storage, so it became its own product alongside `Mauve.Sandbox` (ADR-0018).

## Decision

1. **Separate product root.** Storage is `Mauve.Storage` (generic blob store,
   snapshots, references, leases, collection, backend interface, interop),
   `Mauve.Storage.Oci` (diff and chain IDs, unpacking, containers, commit,
   export, zstd), and one project per backend: `Mauve.Storage.Overlay`,
   `Mauve.Storage.Btrfs`, `Mauve.Storage.Reflink`. It may depend on the BCL,
   `Microsoft.Extensions.Logging.Abstractions`, `Mauve.Sandbox`, and a pinned
   static libzstd. It never depends on `Mauve.Fleet*`, and `Mauve.Sandbox` never
   depends on it. `Mauve.Sandbox` is consumed as a published NuGet package, so the
   dependency direction is enforced by the repository boundary.
   Diagnostics use `MS-STORAGE-NNNN`.
2. **Containerd-style snapshot model.** Snapshots are prepared (writable),
   viewed (read-only), committed (immutable), and removed. Unpacked layers are
   committed snapshots keyed by OCI chain ID, so images share layers.
3. **Three backends behind one interface.** btrfs (subvolume snapshots and
   qgroups), reflink (`FICLONE` full-tree clones; fail closed without reflink
   unless copy fallback is chosen), and overlay (delta directories and overlay
   mounts with `lowerdir+`). Automatic selection prefers btrfs, then reflink,
   then overlay. The appliance uses overlay on its ext4 state filesystem, with
   ext4 project quotas on newly formatted disks.
4. **Filesystem-only metadata.** The store layout (directories, symlinks, small
   state files, modification times) is the database. Every publication is a
   temporary entry, `fsync`, `renameat2`, and a directory `fsync`. Processes
   share a store through `flock`. Leases are locked files, so a crash releases
   them without expiry timers.
5. **Mounts through Mauve.Sandbox.** The store produces a `MountPlan`.
   `Mauve.Sandbox` gains a generic `fsopen`/`fsconfig`/`fsmount`/`move_mount`
   mount that can also be the sandbox root, so overlay mounts are created
   inside the sandbox mount namespace and need no host mount. A root-only
   convenience `MountedRootFs` exists for callers without a sandbox.
   Mauve.Fleet uses the convenience mount: the sandbox launcher creates its
   mounts inside a user namespace, where overlay `trusted.*` attributes on the
   root-owned store are not usable. Fleet runs as root PID 1, mounts each
   generation root `nosuid,nodev` on the host, and detaches it through the
   handle. A PID 1 crash restarts the appliance, which drops its mounts; a
   leftover generation snapshot is removed the next time that generation key
   is prepared.
6. **Rootless through Mauve.Sandbox file operations.** Ownership changes,
   device nodes, privileged extended attributes, and tree clones for rootless
   stores run as bounded batches in a new launcher file-operation mode inside a
   user namespace with the caller's ID map. Ownership-preserving rootless use
   is `StorageIdentity.MappedRootless`: uid 0 in a non-initial user namespace
   mapped by `newuidmap`/`newgidmap`, with the mapping fingerprint persisted
   and enforced at open, so no native worker is needed for it.
7. **Policy-driven unpacking.** Full OCI fidelity is the library default.
   Mauve.Fleet opts into `OciUnpackPolicy.Strict`, which keeps its previous
   behaviour (no set-user-ID bits, devices, FIFOs, or extended attributes).
   Strict link containment is lexical: absolute targets are anchored at the
   layer root and rewritten as relative targets, and targets whose `..`
   components leave the root are rejected. A contained target no longer has
   to exist at unpack time, because layers are unpacked independently and the
   kernel resolves every link inside the workload root after `pivot_root`.
   This supersedes the existence and cycle checks of ADR-0010 decision 4;
   containment, hard-link, device, FIFO, and set-ID rules are unchanged.
8. **libzstd, pinned and statically linked.** zstd layers need a decoder that
   the BCL does not provide. libzstd (BSD-3-Clause) is pinned by SHA-256 in
   `eng/versions.env`, built from source, and statically linked into Native
   AOT binaries.
9. **Lazy pull is a seam only.** `IBlobRangeSource` defines range reads for
   eStargz and SOCI; lazy materialization fails closed until a FUSE
   implementation is designed.

## Rejected alternatives

- **Keep the flattened per-image directory.** Simple, but no sharing,
  eviction, commit, or fidelity.
- **A metadata database (SQLite, JSON index).** Adds a dependency or a second
  source of truth that can disagree with the filesystem after a crash.
- **Managed zstd decoder.** No maintained, AOT-friendly, minimal-dependency
  implementation; writing one is a large attack surface to own.
- **Host overlay mounts as the only mount path.** Needs root on the host and
  can leak mounts on crash. The plan-based sandbox mount remains the default
  for other consumers; Fleet uses the host mount only because it already runs
  as root and needs `trusted.*` overlay attributes (decision 5).

## Consequences

- `Mauve.Fleet.Oci` keeps the registry client and authentication only.
  `DigestStagingStore` and `OciLayerMaterializer` are removed.
- Mauve.Fleet keeps its store at `<ImageRoot>/store` with the overlay backend.
- Existing appliances migrate once at boot: verified blobs are imported,
  images are unpacked again on the next pull, and old flattened and overlay
  directories are deleted. Migration waits while an old root is mounted.
- Fleet keeps an image reference for every unpacked image and does not yet
  run garbage collection, so unpacked images accumulate until collection is
  wired in.
- The appliance kernel enables quota support, and new state disks are created
  with ext4 `project` and `quota` features. Existing disks keep working but
  quota requests on them fail closed.
- `Mauve.Sandbox` gains two generic capabilities (FEAT-20) without learning
  about storage.
