#!/usr/bin/env bash
# shellcheck disable=SC2154
set -euo pipefail
# shellcheck source=eng/common.sh
source "$(dirname "$0")/common.sh"
# shellcheck source=eng/versions.env
source "${repo_root}/eng/versions.env"

# Downloads and SHA-256-verifies the pinned zstd source tarball, caching it
# under artifacts/cache. Prints the cached tarball's path.
(($# == 0)) || {
  printf '[MS-STORAGE-0101] usage: %s\n' "$0" >&2
  exit 64
}
require_commands curl sha256sum

tarball="${artifacts_dir}/cache/zstd-${ZSTD_VERSION}.tar.gz"
mkdir -p "$(dirname "${tarball}")"
if [[ -f "${tarball}" && "$(sha256_file "${tarball}")" == "${ZSTD_SHA256}" ]]; then
  printf '%s\n' "${tarball}"
  exit 0
fi

partial="${tarball}.partial"
rm -f "${partial}"
curl --connect-timeout 15 --max-time 300 --fail --silent --show-error --location \
  --retry 5 --retry-all-errors --retry-delay 2 \
  --output "${partial}" "${ZSTD_URL}"
if [[ "$(sha256_file "${partial}")" != "${ZSTD_SHA256}" ]]; then
  rm -f "${partial}"
  printf '[MS-STORAGE-0103] Checksum mismatch for zstd %s.\n' "${ZSTD_VERSION}" >&2
  exit 65
fi
mv "${partial}" "${tarball}"
printf '%s\n' "${tarball}"
