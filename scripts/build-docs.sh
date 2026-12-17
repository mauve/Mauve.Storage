#!/usr/bin/env bash
# Builds the documentation site for one version.
# Usage: scripts/build-docs.sh --source DIR --ref GIT_REF --version VERSION --out DIR
#   --source   checkout of the documented ref (defaults to this repository)
#   --ref      Git reference for links to repository files (defaults to HEAD's commit)
#   --version  site version folder: "main" or a SemVer version (defaults to "main")
#   --out      output directory; the built site is written to OUT/site
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source_dir="$root"
git_ref=""
version="main"
out="$root/artifacts/docs"

while (( $# > 0 )); do
    case "$1" in
        --source) source_dir="$(cd "$2" && pwd)"; shift 2 ;;
        --ref) git_ref="$2"; shift 2 ;;
        --version) version="$2"; shift 2 ;;
        --out) out="$(mkdir -p "$2" && cd "$2" && pwd)"; shift 2 ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
done
if [[ -z "$git_ref" ]]; then
    git_ref="$(git -C "$source_dir" rev-parse HEAD)"
fi

staging="$out/staging"
rm -rf "$staging" "$out/site"
mkdir -p "$staging/bin"

# Build the documented runtime from the documented ref with that ref's own SDK and lock files.
(cd "$source_dir" && dotnet build src/Mauve.Storage/Mauve.Storage.csproj -c Release)
cp "$source_dir/src/Mauve.Storage/bin/Release/net10.0/Mauve.Storage.dll" \
   "$source_dir/src/Mauve.Storage/bin/Release/net10.0/Mauve.Storage.xml" "$staging/bin/"
(cd "$source_dir" && dotnet build src/Mauve.Storage.Oci/Mauve.Storage.Oci.csproj -c Release)
cp "$source_dir/src/Mauve.Storage.Oci/bin/Release/net10.0/Mauve.Storage.Oci.dll" \
   "$source_dir/src/Mauve.Storage.Oci/bin/Release/net10.0/Mauve.Storage.Oci.xml" "$staging/bin/"
(cd "$source_dir" && dotnet build src/Mauve.Storage.Overlay/Mauve.Storage.Overlay.csproj -c Release)
cp "$source_dir/src/Mauve.Storage.Overlay/bin/Release/net10.0/Mauve.Storage.Overlay.dll" \
   "$source_dir/src/Mauve.Storage.Overlay/bin/Release/net10.0/Mauve.Storage.Overlay.xml" "$staging/bin/"
(cd "$source_dir" && dotnet build src/Mauve.Storage.Btrfs/Mauve.Storage.Btrfs.csproj -c Release)
cp "$source_dir/src/Mauve.Storage.Btrfs/bin/Release/net10.0/Mauve.Storage.Btrfs.dll" \
   "$source_dir/src/Mauve.Storage.Btrfs/bin/Release/net10.0/Mauve.Storage.Btrfs.xml" "$staging/bin/"
(cd "$source_dir" && dotnet build src/Mauve.Storage.Reflink/Mauve.Storage.Reflink.csproj -c Release)
cp "$source_dir/src/Mauve.Storage.Reflink/bin/Release/net10.0/Mauve.Storage.Reflink.dll" \
   "$source_dir/src/Mauve.Storage.Reflink/bin/Release/net10.0/Mauve.Storage.Reflink.xml" "$staging/bin/"
# Referenced assemblies let docfx resolve the Mauve.Sandbox types used in the public API.
sandbox_version="$(sed -n 's|.*Include="Mauve.Sandbox" Version="\([^"]*\)".*|\1|p' "$source_dir/Directory.Packages.props")"
package_root="$(cd "$source_dir" && dotnet msbuild src/Mauve.Storage/Mauve.Storage.csproj -getProperty:NuGetPackageRoot | tr -d '[:space:]')"
cp "$package_root/mauve.sandbox/$sandbox_version/lib/net10.0/Mauve.Sandbox.dll" "$staging/bin/"

# The site configuration, template, tooling and llms.txt fallback come from this repository.
cp "$root/eng/docs/docfx.json" "$staging/"
cp -R "$root/eng/docs/template" "$staging/template"
llms="$source_dir/llms.txt"
if [[ ! -f "$llms" ]]; then
    llms="$root/llms.txt"
fi

(cd "$root/eng/docs" && dotnet tool restore --configfile "$root/NuGet.Config")
docfx() { (cd "$root/eng/docs" && dotnet tool run docfx -- "$@"); }

docfx metadata "$staging/docfx.json" --warningsAsErrors
dotnet run --project "$root/eng/docs/DocsTool/DocsTool.csproj" -c Release -- stage \
    --source "$source_dir" --ref "$git_ref" --version "$version" --llms "$llms" --out "$staging"
docfx build "$staging/docfx.json" --warningsAsErrors

# Serve the staged Markdown next to the HTML so agents can fetch plain-text pages.
(cd "$staging" && find . -name '*.md' -not -path './apimd/*' -not -path './_site/*' -not -path './template/*' \
    -exec cp --parents {} _site/ \;)
cp "$staging/index.md" "$staging/_site/README.md"

mv "$staging/_site" "$out/site"
echo "Built documentation version $version at $out/site"
