#!/usr/bin/env bash
# Builds the documentation site for this checkout and verifies versioned publishing
# (latest selection, root mirror, canonical links and versions.json) in a scratch Pages tree.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"
command -v jq >/dev/null

out="$root/artifacts/docs"
bash scripts/build-docs.sh --version main --out "$out"
site="$out/site"
site_url="https://mauve.github.io/Mauve.Storage"

fail() {
    echo "Documentation verification failed: $*" >&2
    exit 1
}

for file in index.html README.md FEATURES.md CHANGELOG.md llms.txt llms-full.txt docs/ERROR_CODES.md \
    api/Mauve.Storage.html; do
    [[ -f "$site/$file" ]] || fail "missing $file"
done
grep -q "$site_url/main/llms-full.txt" "$site/llms.txt" || fail "llms.txt links are not version-specific"
if grep -q "$site_url/latest/" "$site/llms.txt"; then
    fail "llms.txt still links to latest"
fi
grep -q '^# Public API summary' "$site/llms-full.txt" || fail "llms-full.txt has no API summary"
grep -q '^## Class StorageStore' "$site/llms-full.txt" || fail "llms-full.txt API summary lacks StorageStore"

pages="$out/pages-test"
rm -rf "$pages"
publish() {
    dotnet run --project eng/docs/DocsTool/DocsTool.csproj -c Release --no-build -- publish \
        --site "$site" --version "$1" --pages "$2"
}

publish 1.0.0 "$pages"
publish main "$pages"
publish 1.2.0-beta.1 "$pages"
publish 1.1.0 "$pages"
publish 1.0.1 "$pages"

jq -e '.folder == "" and .version == "1.1.0" and .latest == "1.1.0"
    and .versions == ["main", "1.2.0-beta.1", "1.1.0", "1.0.1", "1.0.0"]' "$pages/versions.json" >/dev/null \
    || fail "root versions.json is incorrect"
jq -e '.folder == "latest" and .version == "1.1.0"' "$pages/latest/versions.json" >/dev/null \
    || fail "latest/versions.json is incorrect"
jq -e '.folder == "1.0.0" and .version == "1.0.0" and .latest == "1.1.0"' "$pages/1.0.0/versions.json" >/dev/null \
    || fail "1.0.0/versions.json is incorrect"
[[ -f "$pages/.nojekyll" ]] || fail "missing .nojekyll"

# Unversioned URLs resolve directly from the root mirror of the latest release.
[[ -f "$pages/api/Mauve.Storage.html" ]] || fail "root mirror lacks API pages"
[[ -f "$pages/llms.txt" ]] || fail "root mirror lacks llms.txt"
grep -q "<link rel=\"canonical\" href=\"$site_url/1.1.0/index.html\">" "$pages/index.html" \
    || fail "root index.html lacks the canonical link"
grep -q "<link rel=\"canonical\" href=\"$site_url/1.1.0/api/Mauve.Storage.html\">" \
    "$pages/latest/api/Mauve.Storage.html" || fail "latest API page lacks the canonical link"
if grep -q 'rel="canonical"' "$pages/1.1.0/index.html"; then
    fail "exact-version pages must not declare another canonical page"
fi

# Refreshing the root mirror removes stale root files but keeps every version folder.
touch "$pages/stale.html"
publish main "$pages"
[[ ! -e "$pages/stale.html" ]] || fail "stale root content was not removed"
for version in main 1.2.0-beta.1 1.1.0 1.0.1 1.0.0 latest; do
    [[ -f "$pages/$version/index.html" ]] || fail "version folder $version was removed"
done

# Without a stable release, the newest prerelease becomes latest.
prerelease_pages="$out/pages-test-prerelease"
rm -rf "$prerelease_pages"
publish main "$prerelease_pages"
publish 2.0.0-alpha.2 "$prerelease_pages"
publish 2.0.0-alpha.10 "$prerelease_pages"
publish 2.0.0-alpha.18446744073709551616 "$prerelease_pages"
jq -e '.latest == "2.0.0-alpha.18446744073709551616"' "$prerelease_pages/versions.json" >/dev/null \
    || fail "prerelease latest selection is incorrect"

if publish latest "$pages" 2>/dev/null; then
    fail "publishing a reserved version name must fail"
fi

echo "Documentation verification complete."
