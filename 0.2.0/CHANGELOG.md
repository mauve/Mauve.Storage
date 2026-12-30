# Changelog

All notable changes to this project will be documented here. The format is
based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and
versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [0.2.0] - 2026-12-17

### Changed

- Ported tests to MTP/MSTest; releases are published as GitHub releases and
  documentation builds are dispatched on release.

### Fixed

- Overlay-dependent tests are skipped when the host kernel lacks overlayfs or
  `/proc/filesystems` is unreadable, before any owned directories are created.

## [0.1.0] - 2026-12-17

### Added

- First standalone release of `Mauve.Storage`, `Mauve.Storage.Oci`,
  `Mauve.Storage.Overlay`, `Mauve.Storage.Btrfs` and `Mauve.Storage.Reflink`,
  extracted with their history from Mauve.Fleet: verified content-addressed
  blobs, typed snapshots with immutable layers, overlay, btrfs and reflink
  backends, policy-driven OCI layer unpacking, commit and diff export,
  references, leases and garbage collection, quotas, rootless operation, mount
  plans and no-link snapshot readers.
- Stable `MS-STORAGE-NNNN` diagnostic codes, including the `01xx` build and
  script codes.
