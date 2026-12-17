#!/usr/bin/env bash
# Packs the five Mauve.Storage packages, verifies the package layout and release notes, and builds and runs a consumer.
# Usage: scripts/verify-packages.sh [VERSION] [OUTPUT_DIR]
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version="${1:-0.1.0}"
if [[ ! "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z.-]+)?$ ]]; then
    echo "Expected a package version such as 0.1.0 or 1.0.0-preview.1." >&2
    exit 1
fi
command -v jq >/dev/null
command -v unzip >/dev/null
mkdir -p "$root/artifacts/obj"
work="$(mktemp -d "$root/artifacts/obj/package-check.XXXXXXXX")"
trap 'rm -rf -- "$work"' EXIT
output="${2:-$work/feed}"
mkdir -p "$output"
output="$(realpath "$output")"
if [[ -n "$(find "$output" -mindepth 1 -maxdepth 1 -print -quit)" ]]; then
    echo "Package output directory must be empty: $output" >&2
    exit 1
fi

cd "$root"
commit="$(git rev-parse HEAD)"
if ! grep -qE "^## \[$version\] - [0-9]{4}-[0-9]{2}-[0-9]{2}\s*$" CHANGELOG.md; then
    echo "Changelog section missing for $version" >&2
    exit 1
fi
packages=(Mauve.Storage Mauve.Storage.Btrfs Mauve.Storage.Oci Mauve.Storage.Overlay Mauve.Storage.Reflink)
for package in "${packages[@]}"; do
    dotnet pack "src/$package/$package.csproj" -c Release --no-restore -o "$output" \
        "-p:Version=$version" "-p:PackageVersion=$version" "-p:SourceRevisionId=$commit" \
        -p:ContinuousIntegrationBuild=true
    if ! unzip -p "$output/$package.$version.nupkg" '*.nuspec' | grep -q '<releaseNotes>'; then
        echo "$package is missing release notes." >&2
        exit 1
    fi
done

jq --arg version "$version" \
    '(.packages[].dependencies[]? | select(.version == "$VERSION") | .version) = $version' \
    eng/package-manifest.json > "$work/package-manifest.json"
dotnet tool run governance -- maintainer packages verify "$output" "$version" "$work/package-manifest.json"

sandbox_feed="${SANDBOX_FEED:-}"
sandbox_source=""
if [[ -n "$sandbox_feed" ]]; then
    sandbox_source="<add key=\"sandbox\" value=\"$sandbox_feed\" />"
fi
cat >"$work/NuGet.Config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration><packageSources><clear /><add key="local" value="$output" />$sandbox_source<add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources></configuration>
EOF
printf '<Project />\n' >"$work/Directory.Build.props"
printf '<Project />\n' >"$work/Directory.Packages.props"
mkdir "$work/consumer"
cat >"$work/consumer/Program.cs" <<'EOF'
using Mauve.Storage;

System.Console.WriteLine(ReferenceName.Create("refs/main").Value);
EOF
{
    echo '<Project Sdk="Microsoft.NET.Sdk">'
    echo '  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>'
    echo '  <ItemGroup>'
    for package in "${packages[@]}"; do
        echo "    <PackageReference Include=\"$package\" Version=\"[$version]\" />"
    done
    echo '  </ItemGroup>'
    echo '</Project>'
} >"$work/consumer/Consumer.csproj"
dotnet restore "$work/consumer/Consumer.csproj" --configfile "$work/NuGet.Config" --packages "$work/packages"
dotnet build "$work/consumer/Consumer.csproj" -c Release --no-restore
result="$(dotnet run --project "$work/consumer/Consumer.csproj" -c Release --no-build --no-restore)"
if [[ "$result" != "refs/main" ]]; then
    echo "Consumer returned unexpected output: $result" >&2
    exit 1
fi
echo "Package layout and consumer verified for $version."
