# Field feedback, December 2026

[Follow-up on 1.7.4](follow-up/README.md) — Accepted locally on 2026-12-16. Linked sources, symbol resolution, workspace signals and tool guidance for 1.7.5. [Validation](follow-up/validation.md)

These independent tasks share one branch, integration build and final review. The examples use synthetic inputs. No customer files are needed.

- [Search coverage and extension filters](search.md) — Accepted locally on 2026-12-15. Tasks 1–2 cover partial managed scans and extension validation. [Validation](validation.md)
- [Workspace state and diagnostics](workspace.md) — Accepted locally on 2026-12-15. Tasks 3–4 cover stale evidence and bounded load diagnostics. Test fixtures that change the process directory run in isolation. [Validation](validation.md)
- [File previews and source navigation](navigation.md) — Accepted locally on 2026-12-15. Tasks 5–7 cover preview ranges, declaration grouping and filters, overload selection and test directory scans. [Validation](validation.md)

Acceptance requires focused regressions, SourceStructure, a Release build, the main suite, analyzer lifecycle tests, public MCP checks on the changed build and independent review. The branch must pass CI before merge. The requested merge includes the 1.7.4 patch version in Version, AssemblyVersion and FileVersion. The built server reported 1.7.4 before CI.
