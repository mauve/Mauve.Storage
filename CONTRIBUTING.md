# Contributing

1. Read [docs/AGENT_INSTRUCTIONS.md](docs/AGENT_INSTRUCTIONS.md), [style-guide.md](style-guide.md) and
   [governance.md](governance.md).
2. Associate every change with a requirement in
   [docs/Requirements/](docs/Requirements/FEAT-21-Mauve-Storage.md). Keep capability
   claims truthful: **IMPLEMENTED**, **PARTIAL**, **PLANNED** or
   **PROTECTED/ENVIRONMENT-GATED**.
3. Tag every test with `[Feature("FEAT-21")]` and `[Requirement("FEAT-21-nnn")]`.
4. Give each visible warning or error a documented `MS-STORAGE-NNNN` code in
   [docs/ERROR_CODES.md](docs/ERROR_CODES.md).
5. Warnings are errors. Run `bash scripts/verify.sh` before opening a pull request.
6. Add a `CHANGELOG.md` entry under `Unreleased` for user-visible changes.
