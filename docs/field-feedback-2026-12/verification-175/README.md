# Field verification of 1.7.5

[December feedback](../README.md) · [Validation](validation.md)

- [Linked declarations and derived interfaces](implementations.md) — RF-010, RF-060. Accepted locally on 2026-12-17. [Validation](validation.md)
- [Search limits, counting and coverage](counts.md) — RF-021, RF-059, RF-002/006. Accepted locally on 2026-12-17. [Validation](validation.md)
- [Compilation context at a file position](conditions.md) — RF-057, preprocessor request. Accepted locally on 2026-12-17. [Validation](validation.md)
- [Project dependents and inputs](projects.md) — Project graph request. Accepted locally on 2026-12-17. [Validation](validation.md)
- [Readable skeletons and directory pages](skeletons.md) — Skeleton feedback. Accepted locally on 2026-12-17. [Validation](validation.md)
- [Assessment of the field reply](evidence.md) — RF-057, RF-059, RF-002/006. Analysis complete, field limitations recorded on 2026-12-17. [Validation](validation.md)
- [Prevent repeated log tail amplification](logs.md) — RF-061. Accepted locally on 2026-12-17. [Validation](validation.md)
- [Explain slow and incomplete managed scans](timing.md) — RF-002, RF-006, RF-059. Accepted locally on 2026-12-17. [Validation](validation.md)

These are independent tasks integrated in one worktree on top of search-performance (8894d88). The coordinator owns shared help, catalog measurements and evidence. Use synthetic data for regressions. Local acceptance requires independent review, a Release build, focused tests, SourceStructure, the main suite and public tool checks on the changed server.
