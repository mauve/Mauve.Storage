# Mauve.Storage features

This guide is the feature overview for Mauve.Storage. Each section names the
owning requirement in [FEAT-21](https://github.com/mauve/Mauve.Storage/blob/06cd7a2854bc660d4d848e35348f91d447560501/docs/Requirements/FEAT-21-Mauve-Storage.md) and
its evidence status. **IMPLEMENTED** items are covered by portable tests;
**PROTECTED/ENVIRONMENT-GATED** items are evidence only where the named lane
ran (overlayfs, btrfs, XFS, rootless or privileged); **PLANNED** items do not
exist yet. Per-requirement evidence is in
[docs/validation-gaps.md](https://github.com/mauve/Mauve.Storage/blob/06cd7a2854bc660d4d848e35348f91d447560501/docs/validation-gaps.md). Installation is described
in the [README](index.md#packages); diagnostics are in
[ERROR_CODES.md](docs/ERROR_CODES.md).

## Store verified content

Blobs are addressed by `sha256:` or `sha512:` digest; ingest verifies digest
and size before a blob becomes visible (FEAT-21-002). Metadata is
crash-consistent and safe across processes (FEAT-21-003). **IMPLEMENTED.**

## Snapshots and layers

A typed snapshot model with active, committed and view snapshots (FEAT-21-005)
and layer immutability (FEAT-21-006). `OciLayerStore` keys unpacked layer
stacks by OCI chain ID so images that share a base share snapshots.
**IMPLEMENTED.**

## Choose a backend

Capability probing selects a backend (FEAT-21-004):

- **Overlay** (FEAT-21-007): overlayfs layer directories on ext4, XFS and tmpfs.
- **Btrfs** (FEAT-21-008): subvolumes, read-only snapshots and qgroup quotas.
- **Reflink** (FEAT-21-009): `FICLONE` tree clones, with an explicit copy
  fallback for tests.

Backend logic is **IMPLEMENTED**; real kernel behavior is
**PROTECTED/ENVIRONMENT-GATED** by lane.

## Unpack and export OCI layers

Policy-driven unpacking of uncompressed, gzip and zstd layers (FEAT-21-010)
with path containment (FEAT-21-011), compression and diff ID verification
(FEAT-21-012), and commit and diff export (FEAT-21-013). zstd uses a pinned,
statically linked libzstd. **IMPLEMENTED.**

## Manage lifetime and capacity

Named references, leases and garbage collection (FEAT-21-014), per-container
quotas (FEAT-21-015), single-victim LRU eviction of snapshot-only content
(FEAT-21-030). **IMPLEMENTED.**

## Run rootless and mount

Rootless operation, including mapped stores (FEAT-21-016), mount plans and
convenience mounts (FEAT-21-017), descriptor-pinned mount plans (FEAT-21-024)
and descriptor-rooted store opening (FEAT-21-025). Plans are applied through
[Mauve.Sandbox](https://github.com/mauve/Mauve.Sandbox). Portable logic is
**IMPLEMENTED**; rootless and mount behavior is **PROTECTED/ENVIRONMENT-GATED**.

## Read snapshots without following links

Contained single-tree reads, leased full-tree and overlay snapshot readers,
no-link file streaming, metadata and directory listing, merged snapshot access,
entry handles, and root and pin identity checks (FEAT-21-021 to FEAT-21-029,
FEAT-21-031 to FEAT-21-034). **IMPLEMENTED.**

## Observe and measure

`LoggerMessage` source-generated logging, a `Mauve.Storage` meter and stable
`MS-STORAGE-NNNN` codes (FEAT-21-018), the lazy materialization seam
(FEAT-21-019), bounded streaming and performance evidence (FEAT-21-020).

## Known limits

- Linux only. Native libzstd linking is built for `linux-x64` and
  `linux-arm64`; musl publishes must supply a static library through
  `MauveZstdStaticLibrary`.
- Delta-tree entry handles are not supported.
- Shipping libzstd inside the NuGet packages for consumer Native AOT publishes
  is **PLANNED**; see [docs/RELEASING.md](https://github.com/mauve/Mauve.Storage/blob/06cd7a2854bc660d4d848e35348f91d447560501/docs/RELEASING.md).
