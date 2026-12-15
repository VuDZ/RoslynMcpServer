# Search coverage and extension filters

Accepted locally on 2026-12-15. Tasks 1–2 cover partial managed scans and extension validation. [Validation](validation.md)

### 1. Keep useful results on read failures (RF-002, RF-006, RF-017)

Make managed search survive I/O and access errors during file and directory enumeration and line reads, including failures after iteration starts. Retain matches, continue where possible and flag partial coverage with counts and a bounded sample. A timeout, unreadable input or result limit must be distinguishable from a complete empty search. Keep cancellation distinct. Test a mid-read failure deterministically and cover zero matches.

### 2. Accept common extension spellings (RF-007, RF-035)

Accept `cs`, `.cs`, `*.cs` and lists, keep standalone `*`. Reject file names and unsupported masks with guidance. Use one validation path before selecting managed search or ripgrep. Include the scanned count for managed zero hits, distinguish zero eligible files and state the matching mode. Do not invent counts for ripgrep. Keep literal matching literal. Test a path inside `tests` and a genuine no-hit search.

Scope includes UtilityTools search, supporting search types, ripgrep integration if needed and their tests.
