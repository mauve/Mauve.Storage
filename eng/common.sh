#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
artifacts_dir="${MAUVE_ARTIFACTS_DIR:-${repo_root}/artifacts}"
export repo_root artifacts_dir

export LC_ALL=C
export TZ=UTC

require_commands() {
  local missing=()
  local command
  for command in "$@"; do
    command -v "${command}" >/dev/null 2>&1 || missing+=("${command}")
  done
  if ((${#missing[@]})); then
    printf '[MS-STORAGE-0102] Missing required commands: %s\n' "${missing[*]}" >&2
    exit 69
  fi
}

sha256_file() {
  sha256sum "$1" | awk '{print $1}'
}
