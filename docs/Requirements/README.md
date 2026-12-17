# Feature specification lifecycle

This editable guide starts from a Mauve.Governance template. Adapt it to this
repository without weakening the installed [policy](../../governance.md) or the
[original Mauve.Governance Policy](https://github.com/mauve/Mauve.Governance/blob/main/src/templates/docs/governance.md).
It is not manifest-owned; updates do not replace it.

## Active features

[FEAT-21](FEAT-21-Mauve-Storage.md) owns Mauve.Storage. Its Status section
records which capabilities are **IMPLEMENTED**, **PARTIAL**, **PLANNED** or
**PROTECTED/ENVIRONMENT-GATED**; the [validation ledger](../validation-gaps.md)
records which test lanes have actually run. A documented test is not proof that
it ran.

Each feature document records Status, Capability, Context, Requirements,
Metrics Impact, Verification and Diagrams. Each requirement has a unique
`### FEAT-<id>-<requirement>` heading with **Security:** evidence.

## Planned work and decisions

Keep proposals and unimplemented requirements in `Planned/` with an explicit
**PLANNED** status and promote them with their implementation and tests.
Record material decisions in `docs/Architecture/ADR-*.md`.
