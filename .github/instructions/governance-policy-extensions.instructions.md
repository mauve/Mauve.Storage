---
applyTo: "docs/Policies/POL-*.md"
---

# Review policy-extension changes

> **Managed file: do not edit directly.** Propose generic changes to the
> [original Mauve.Governance Policy](https://github.com/mauve/Mauve.Governance/blob/main/src/Mauve.Governance.Templates/templates/docs/governance.md);
> keep repository-specific rules in consumer-owned policy extensions.

Review additions, changes and removals against
[governance.md](../../governance.md), the
[extension guide](../../docs/Policies/README.md), related features and ADRs:

- Follow the canonical policy's
  [requirement language](https://github.com/mauve/Mauve.Governance/blob/main/src/Mauve.Governance.Templates/templates/docs/governance.md#requirement-language)
  and [ownership and extension rules](https://github.com/mauve/Mauve.Governance/blob/main/src/Mauve.Governance.Templates/templates/docs/governance.md#mg-pol-001---ownership-and-profiles).
- Check stable IDs, owner, scope, rationale, explicit behavior, applicable paths
  and environments. Check cited policy IDs, local values and evidence links.
- Flag conflicts with or weakening of mandatory framework policy, duplicate
  ownership and unclear effects on related requirements.
- Check the policy's requirement language: short, direct sentences, common
  words, consistent defined technical terms and one observable rule per
  sentence. Flag ambiguous modals, lowercase requirement words and BCP 14
  keywords whose strength changes the intended behavior.
- Distinguish required gates from planned, unavailable or protected checks.
  Do not treat an extension document, an unrun review or missing evidence as
  a passing gate or test.
- For removals or replacements, check affected rules, references and migration.

Report concrete, actionable findings with IDs, file/line evidence and impact.
These instructions guide review; they are not an enforced gate or proof that
a review or test ran.
