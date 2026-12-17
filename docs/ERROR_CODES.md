# Mauve.Storage diagnostic codes

Every visible Mauve.Storage warning or error carries a stable `MS-STORAGE-NNNN` code. Codes `0001`–`0099` are runtime diagnostics catalogued in `StorageErrorCodes` (`Definitions`); codes `01xx` are emitted by the repository's build and verification scripts. Codes are never reused.

## Runtime diagnostics

| Code | Severity | Requirement | Meaning | Operator action |
| --- | --- | --- | --- | --- |
| `MS-STORAGE-0001` | Error | FEAT-21-003 | The storage root, layout, backend record, or store lock could not be opened. | Check that the root exists on a supported local filesystem, is writable by the caller, and was created by the same backend and format version. |
| `MS-STORAGE-0002` | Error | FEAT-21-004 | The selected storage backend or a requested capability is not supported by the host or the store filesystem. | Select a backend whose probe succeeds, move the store to a supporting filesystem, or remove the unsupported request. |
| `MS-STORAGE-0003` | Error | FEAT-21-002 | Content did not match its expected digest, diff ID, or size, so it was not published. | Re-fetch the content from a trusted source; the store was left unchanged. |
| `MS-STORAGE-0004` | Error | FEAT-21-005 | A requested blob, snapshot, or reference does not exist in the store. | Ingest or unpack the content first, or correct the requested key. |
| `MS-STORAGE-0005` | Error | FEAT-21-005 | A snapshot key or reference name already exists. | Choose a unique key, or remove the existing entry when it is no longer used. |
| `MS-STORAGE-0006` | Error | FEAT-21-014 | A snapshot or blob is still a parent, referenced, leased, or mounted, so it was not removed. | Remove dependent snapshots, references, leases, and mounts first. |
| `MS-STORAGE-0007` | Error | FEAT-21-011 | Layer content or a snapshot pin was rejected by validation or path containment rules. | Inspect the reported entry or snapshot; use trusted storage and a compliant image or an explicitly reviewed unpack policy. |
| `MS-STORAGE-0008` | Error | FEAT-21-011 | Layer content or storage inventory exceeded a configured size, entry count, or path length limit. | Use a smaller image or reduce the store inventory; raise configurable limits only after review. |
| `MS-STORAGE-0009` | Error | FEAT-21-015 | A quota was requested but the store filesystem cannot enforce it (missing project quota or qgroup support, or rootless mode). | Format the filesystem with project quota support, enable btrfs quotas, run as root, or remove the quota request. |
| `MS-STORAGE-0010` | Error | FEAT-21-003 | A storage filesystem operation failed; the detail includes the operation and errno. | Inspect the errno and free space, fix the host condition, and retry. |
| `MS-STORAGE-0011` | Information | FEAT-21-014 | Garbage collection completed and reports reclaimed blobs, snapshots, and bytes. | No action required. |
| `MS-STORAGE-0012` | Warning | FEAT-21-003 | An incomplete or corrupt store entry was discarded during open or garbage collection. | No action required unless repeated; repeated discards indicate crashes or disk faults. |
| `MS-STORAGE-0013` | Error | FEAT-21-019 | Lazy materialization was requested but is not implemented. | Pull and unpack the full layer instead. |
| `MS-STORAGE-0014` | Error | FEAT-21-017 | A snapshot mount could not be created or removed. | Inspect the errno; ensure the caller has mount privileges in its mount namespace and that the backend filesystem supports the mount. |
| `MS-STORAGE-0015` | Error | FEAT-21-007 | A snapshot chain exceeded the backend's maximum layer depth. | Flatten the image or reduce its layer count. |
| `MS-STORAGE-0016` | Information | FEAT-21-010 | A layer was unpacked into a committed snapshot. | No action required. |
| `MS-STORAGE-0017` | Error | FEAT-21-012 | Compressed content could not be decompressed or used an unsupported media type. | Use a gzip, zstd, or uncompressed tar layer and verify the blob. |
| `MS-STORAGE-0018` | Warning | FEAT-21-014 | Garbage collection could not reach the configured free-space or size target because all remaining content is in use. | Release references or leases, or increase store capacity. |

## Build and verification diagnostics

| Code | Severity | Requirement | Meaning | Operator action |
| --- | --- | --- | --- | --- |
| `MS-STORAGE-0101` | Error | FEAT-21-012 | A repository script or helper was invoked with missing or invalid arguments. | Read the printed usage line and rerun with the documented arguments. |
| `MS-STORAGE-0102` | Error | FEAT-21-012 | A required command or the zstd static library is missing for the libzstd build or a Native AOT publish. | Install the listed commands, or pass `MauveZstdStaticLibrary` for musl publishes. |
| `MS-STORAGE-0103` | Error | FEAT-21-012 | A fetched libzstd source tarball does not match its pinned SHA-256 in `eng/versions.env`. | Delete the cached tarball and refetch; never bypass the pin. |
| `MS-STORAGE-0104` | Error | FEAT-21-012 | The libzstd build or Native AOT link was asked for an unsupported runtime identifier. | Use a supported `linux-x64`, `linux-arm64`, `linux-musl-x64` or `linux-musl-arm64` identifier. |
| `MS-STORAGE-0105` | Error | FEAT-21-016 | The caller lacks at least 65535 subordinate ids in `/etc/subuid` and `/etc/subgid` for the mapped-userns helper. | Provision the allocation for the caller in both files and retry. |
