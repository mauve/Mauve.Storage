---
applyTo: "docs/Requirements/FEAT-*.md,docs/Requirements/Planned/FEAT-*.md"
---

# Review feature-document changes

> **Managed file: do not edit directly.** Propose generic changes to the
> [original Mauve.Governance Policy](https://github.com/mauve/Mauve.Governance/blob/main/src/Mauve.Governance.Templates/templates/docs/governance.md);
> keep repository-specific guidance outside managed paths.

Review the PR diff and repository context:

- Follow the canonical policy's
  [requirement language](https://github.com/mauve/Mauve.Governance/blob/main/src/Mauve.Governance.Templates/templates/docs/governance.md#requirement-language),
  [feature and traceability rules](https://github.com/mauve/Mauve.Governance/blob/main/src/Mauve.Governance.Templates/templates/docs/governance.md#mg-pol-003---test-metadata-and-traceability),
  and [observed evidence rules](https://github.com/mauve/Mauve.Governance/blob/main/src/Mauve.Governance.Templates/templates/docs/governance.md#mg-pol-004---observed-test-evidence).
- Follow [governance.md](../../governance.md), the
  [feature lifecycle](../../docs/Requirements/README.md), applicable
  `docs/Policies/POL-*.md` extensions and ADRs. Flag weakened policy or
  conflicts, duplicate ownership and incompatible acceptance conditions across
  active and planned requirements; cite the affected IDs and behavior.
- Check the documented feature template under its active/planned rules:
  ordered sections, stable unique IDs, accurate Status, explicit
  Security/Acceptance lines, Metrics Impact, Verification and Diagrams or
  justified omission.
- Check the policy's requirement language: short, direct sentences, common
  words, consistent defined technical terms and one observable rule per
  sentence. Flag vague or ambiguous modals, lowercase requirement words and
  BCP 14 keywords whose strength changes the intended behavior.
- Flag wording that requires continuous updates: current/default versions,
  implementation inventories, detailed rollout/status reports and test-run
  summaries. Keep durable requirements and necessary static historical context;
  link to code/build metadata and evidence instead of copying their snapshots.
  Keep mandatory Status/Verification concise; do not remove required sections.
  Distinguish normative compatibility constraints from incidental current values.
- For active additions or changes, trace every acceptance condition to the
  actual implementation and behavioral tests, including failure/security
  paths. Check references, source traceability, `docs/validation-gaps.md`,
  metrics/diagnostics and affected architecture. Report incomplete or incorrect
  coverage; existing code may already satisfy a clarified requirement.
- Compare validation-target applicability with `docs/validation-targets.md`,
  implementation boundaries, test restrictions, `docs/validation-gaps.md`,
  and actual target-scoped evidence. Flag unknown targets, unjustified
  narrowing or broadening, an omitted declaration whose all-target default is
  incorrect, and applicable targets without suitable tests. Unavailable
  targets are not passing evidence.
- Keep `Planned/` proposals explicitly PLANNED; do not demand implementation
  before promotion. Promotion must accompany implementation, tests and updated
  evidence/status. PARTIAL and environment-gated work must name its gaps.
- For removals, renames or supersession, check the prior owner, callers, tests
  and references. Require the documented retirement/replacement and migration
  rationale; never silently reuse requirement IDs.
- Never count plans, test declarations, source annotations, skipped tests or
  unavailable environments as passing execution evidence. Identify unavailable
  evidence as a gap, not proof of failure or success.

Report only concrete, actionable findings with requirement IDs, file/line
evidence and impact. These instructions guide review; they are not an enforced
gate or proof that a review or test ran.
