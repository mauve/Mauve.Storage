#!/usr/bin/env bash
# Runs a command as uid/gid 0 inside a fresh user namespace whose maps are installed by the
# distribution's newuidmap/newgidmap: 0 -> the caller, 1..65535 -> the caller's /etc/subuid and
# /etc/subgid allocation. The command also gets its own mount namespace. No root is required.
#
# On Ubuntu 24.04+ (kernel.apparmor_restrict_unprivileged_userns=1) the namespace must be created by
# an AppArmor-allowed binary; the holder below is a copy of unshare named mauve-sandbox-launcher, which
# the development profile in Mauve.Build (eng/apparmor-mauve-sandbox-launcher) permits to create user
# namespaces. This is a development-host helper, not the production rootless entry point.
set -euo pipefail

if [ "$#" -eq 0 ]; then
    echo "[MS-STORAGE-0101] usage: $0 command [argument...]" >&2
    exit 64
fi

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
holder_dir="$repo/artifacts/userns-holder"
mkdir -p "$holder_dir"
holder="$holder_dir/mauve-sandbox-launcher"
cp "$(command -v unshare)" "$holder"

user="$(id -un)"
uid="$(id -u)"
gid="$(id -g)"
range() {
    awk -F: -v name="$user" -v id="$1" '($1 == name || $1 == id) && $3 >= 65535 { print $2; exit }' "$2"
}
subuid="$(range "$uid" /etc/subuid)"
subgid="$(range "$uid" /etc/subgid)"
if [ -z "$subuid" ] || [ -z "$subgid" ]; then
    echo "[MS-STORAGE-0105] $user needs at least 65535 ids in /etc/subuid and /etc/subgid" >&2
    exit 69
fi

"$holder" --user sleep infinity &
holder_pid=$!
cleanup() { kill "$holder_pid" 2> /dev/null || true; wait "$holder_pid" 2> /dev/null || true; }
trap cleanup EXIT

# Wait for the holder to have created its namespace.
for _ in $(seq 1 100); do
    if [ "$(readlink "/proc/$holder_pid/ns/user")" != "$(readlink /proc/self/ns/user)" ]; then
        break
    fi
    sleep 0.05
done

newuidmap "$holder_pid" 0 "$uid" 1 1 "$subuid" 65535
newgidmap "$holder_pid" 0 "$gid" 1 1 "$subgid" 65535
nsenter --target "$holder_pid" --user --setuid 0 --setgid 0 unshare --mount -- "$@"
