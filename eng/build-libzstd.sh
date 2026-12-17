#!/usr/bin/env bash
set -euo pipefail

# Builds the pinned zstd source tarball as a static library for Native AOT
# linking and as a matching host shared library for JIT tests. The build uses
# zstd's library-only Makefile target, disables zstd multithread support, and
# installs only headers plus libzstd.a/libzstd.so into the requested prefix.
usage() {
  printf '[MS-STORAGE-0101] usage: %s --source <tarball> --sha256 <hex> --cc <compiler> --output <dir> [--host <triplet>]\n' "$0" >&2
  exit 64
}

source_tarball=
sha256=
compiler=
output=
host=
while (($#)); do
  case "$1" in
    --source) source_tarball="${2:-}"; shift 2 ;;
    --sha256) sha256="${2:-}"; shift 2 ;;
    --cc) compiler="${2:-}"; shift 2 ;;
    --output) output="${2:-}"; shift 2 ;;
    --host) host="${2:-}"; shift 2 ;;
    *) usage ;;
  esac
done
[[ -f "${source_tarball}" && -n "${sha256}" && -n "${compiler}" && -n "${output}" ]] || usage

ar="${compiler%gcc}ar"
ranlib="${compiler%gcc}ranlib"
if [[ "${ar}" == "${compiler}" || ! -x "${ar}" ]]; then
  ar='ar'
fi
if [[ "${ranlib}" == "${compiler}" || ! -x "${ranlib}" ]]; then
  ranlib='ranlib'
fi

stamp="${output}/.build-stamp"
expected_stamp="${sha256} ${compiler} ${ar} ${ranlib} ${host}"
if [[ -f "${stamp}" && "$(<"${stamp}")" == "${expected_stamp}" &&
  -f "${output}/include/zstd.h" &&
  -f "${output}/lib/libzstd.a" &&
  -f "${output}/lib/libzstd.so" ]]; then
  exit 0
fi
printf '%s  %s\n' "${sha256}" "${source_tarball}" | sha256sum -c --status - || {
  printf '[MS-STORAGE-0103] Checksum mismatch for %s.\n' "${source_tarball}" >&2
  exit 65
}

rm -rf "${output}"
work="${output}/src"
mkdir -p "${work}"
tar -xzf "${source_tarball}" -C "${work}" --strip-components=1
make_args=(
  "CC=${compiler}"
  "AR=${ar}"
  "RANLIB=${ranlib}"
  "CFLAGS=-O2 -pipe -fPIC -fstack-protector-strong"
  "PREFIX=${output}"
)
env LDFLAGS="-Wl,-z,relro,-z,now" \
  make -C "${work}/lib" -j"$(nproc)" "${make_args[@]}" lib-nomt >/dev/null
env LDFLAGS="-Wl,-z,relro,-z,now" \
  make -C "${work}/lib" "${make_args[@]}" install-static install-shared install-includes >/dev/null
printf '%s' "${expected_stamp}" > "${stamp}"
