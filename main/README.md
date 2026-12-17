# Mauve.Storage

`Mauve.Storage` is a Native AOT-compatible .NET library for storing OCI image
content for isolated Linux processes. It keeps blobs by verified digest, unpacks
image layers into shared read-only snapshots, and creates writable container
root filesystems on overlayfs, btrfs or reflink-capable file systems. Containers
can be committed back into layers and OCI layer blobs. It needs no container
engine.

- Documentation: <https://mauve.github.io/Mauve.Storage/latest/>
- Feature overview: [FEATURES.md](FEATURES.md)
- Changelog: [CHANGELOG.md](CHANGELOG.md)
- Diagnostic codes: [docs/ERROR_CODES.md](docs/ERROR_CODES.md)
- Requirements: [FEAT-21](https://github.com/mauve/Mauve.Storage/blob/12c6b94b106c046196cdf6756bf01eaa626cdf6c/docs/Requirements/FEAT-21-Mauve-Storage.md)

## Packages

| Package | Contents |
|---|---|
| [`Mauve.Storage`](https://www.nuget.org/packages/Mauve.Storage) | Store, blobs, snapshots, references, leases, garbage collection, mount plans and the backend SPI |
| [`Mauve.Storage.Oci`](https://www.nuget.org/packages/Mauve.Storage.Oci) | OCI layer unpack, unpack policies, commit and diff export |
| [`Mauve.Storage.Overlay`](https://www.nuget.org/packages/Mauve.Storage.Overlay) | overlayfs backend |
| [`Mauve.Storage.Btrfs`](https://www.nuget.org/packages/Mauve.Storage.Btrfs) | btrfs backend |
| [`Mauve.Storage.Reflink`](https://www.nuget.org/packages/Mauve.Storage.Reflink) | reflink backend |

```sh
dotnet add package Mauve.Storage.Oci
dotnet add package Mauve.Storage.Overlay
```

Mauve.Storage targets .NET 10 on Linux. It depends on the BCL,
`Microsoft.Extensions.Logging.Abstractions`, [`Mauve.Sandbox`](https://github.com/mauve/Mauve.Sandbox)
and a pinned, statically linked libzstd. The [package README](https://github.com/mauve/Mauve.Storage/blob/12c6b94b106c046196cdf6756bf01eaa626cdf6c/src/Mauve.Storage/README.md)
has concepts, examples, unpack policies and rootless setup.

## Build and test

The repository uses the .NET 11 SDK (`global.json`).

```sh
dotnet restore Mauve.Storage.slnx
dotnet build Mauve.Storage.slnx -c Release
dotnet test Mauve.Storage.slnx -c Release --no-build
```

Overlay, btrfs, XFS, rootless and privileged lanes are environment-gated and
reported as skipped when unavailable; see
[docs/validation-targets.md](https://github.com/mauve/Mauve.Storage/blob/12c6b94b106c046196cdf6756bf01eaa626cdf6c/docs/validation-targets.md) and
[docs/validation-gaps.md](https://github.com/mauve/Mauve.Storage/blob/12c6b94b106c046196cdf6756bf01eaa626cdf6c/docs/validation-gaps.md). Contributions: see
[CONTRIBUTING.md](https://github.com/mauve/Mauve.Storage/blob/12c6b94b106c046196cdf6756bf01eaa626cdf6c/CONTRIBUTING.md). Releases: see [docs/RELEASING.md](https://github.com/mauve/Mauve.Storage/blob/12c6b94b106c046196cdf6756bf01eaa626cdf6c/docs/RELEASING.md).

## License

MIT, see [LICENSE](https://github.com/mauve/Mauve.Storage/blob/12c6b94b106c046196cdf6756bf01eaa626cdf6c/LICENSE).
