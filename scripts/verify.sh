#!/usr/bin/env bash
# Repository gate: Governance checks, strict build, formatting, portable tests and package checks.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

dotnet tool restore --configfile NuGet.Config
dotnet tool run governance -- repo doctor .
dotnet tool run governance -- repo validate . --strict-planned
dotnet tool run governance -- evidence source generate . artifacts/traceability.json
if [[ "${CI:-}" == true ]]; then
    dotnet restore Mauve.Storage.slnx --locked-mode
else
    dotnet restore Mauve.Storage.slnx
fi
dotnet build Mauve.Storage.slnx -c Release --no-restore
dotnet format Mauve.Storage.slnx --verify-no-changes --no-restore
dotnet test Mauve.Storage.slnx -c Release --no-build
bash scripts/verify-packages.sh "${PACKAGE_VERSION:-0.1.0}" ${PACKAGE_OUTPUT:+"$PACKAGE_OUTPUT"}
dotnet tool run governance -- repo update . --check
dotnet tool run governance -- repo validate . --strict-planned
echo "Repository verification complete."
