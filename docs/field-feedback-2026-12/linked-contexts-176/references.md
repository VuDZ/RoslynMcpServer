# P1. Keep unrelated reference groups separate

[Tasks](README.md) · Accepted locally on 2026-12-17. [Validation](validation.md)

For name-based find_symbol_references and find_usages, split matching qualified names by physical declaring type identity. Preserve actual overload groups and linked declarations across projects. Count and attribute reference spans within the correct group even when a shared call binds to different declarations. Show project or source information to distinguish otherwise identical headings and rows, including pages. Preserve unambiguous outputs, generic and partial declarations, single-pass symbol searches where possible, cancellation and overflow. Cover same-FQN methods in distinct projects, local and shared callers, existing linked cases, overloads and paging. Own name-based reference methods and helpers only in shared NavigationTools, related services and dedicated tests.
