# Validation targets

This editable table lists the environments where this repository must run
its checks. Keep the `portable` row. Add a row for each other required
environment, and describe any prerequisites.

Feature documents can select which targets apply to a feature or requirement.
Tests without `ValidationTarget` metadata apply to every target that applies
to their feature. A target name describes where a check must run; it does not
prove that a run happened there.

For examples of running tests, importing reports, and building a results
matrix, see the
[Mauve.Governance validation-target guide](https://github.com/mauve/Mauve.Governance/blob/main/docs/validation-targets.md).

| Target | Description | Prerequisites |
| --- | --- | --- |
| portable | Portable automated validation | No privileged or external environment |
