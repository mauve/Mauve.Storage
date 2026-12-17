# Releasing Mauve.Storage

## Status

No version has been published. `0.1.0` is prepared in `CHANGELOG.md`. All five
packages depend on a published `Mauve.Sandbox` package (`Directory.Packages.props`),
so release [Mauve.Sandbox](https://github.com/mauve/Mauve.Sandbox) first.
Packaging libzstd for consumer Native AOT publishes is **PLANNED**.

## Prerequisites (external controls)

The workflows do not provision these.

- Repository variables `PRODUCT_HOSTED_ENABLED`, `DOCS_HOSTED_ENABLED` and
  `RELEASE_HOSTED_ENABLED` set to `true` once the controls below are verified.
- On nuget.org, the owner account can create the five package IDs and a NuGet
  Trusted Publishing policy exists for this repository, workflow `release.yml`,
  environment `nuget-staging`, limited to staging. No long-lived API key is used.
- The `nuget-staging` GitHub environment requires maintainer review and is
  restricted to `v*` tags; tag creation is protected.
- GitHub Pages serves the `gh-pages` branch.

## Prepare

1. Run `bash scripts/verify.sh` on the intended commit.
2. Move entries from `Unreleased` to `## [X.Y.Z] - YYYY-MM-DD` in
   `CHANGELOG.md`; merge to `main`.
3. Confirm the version is unused on nuget.org, then push an annotated tag:

   ```sh
   git tag -a v0.1.0 -m "Release v0.1.0"
   git push origin v0.1.0
   ```

The release workflow requires a matching dated changelog section and an
annotated tag on `main`, packs all five projects once, verifies package layout
with `scripts/verify-packages.sh`, stages the packages through Trusted
Publishing after approval, attests them and drafts a GitHub release.

## Documentation

`docs.yml` publishes the site on pushes to `main` (folder `main`) and for each
release (folder `X.Y.Z`, plus `latest` and a root mirror of the newest stable
release) with `scripts/build-docs.sh` and the `DocsTool` publish step.
Verify locally with `bash scripts/verify-docs.sh`.
