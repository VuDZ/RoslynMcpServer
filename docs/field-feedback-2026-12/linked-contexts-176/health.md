# Project compilation health

[Tasks](README.md) · Accepted locally on 2026-12-17. [Validation](validation.md)

Add opt-in includeCompilationHealth to get_project_graph for a single selected project. Use the existing loaded Roslyn snapshot to examine the compilation, including diagnostics without a source location. Summarize total errors and warnings, counts by diagnostic ID, missing predefined types and unresolved dependencies or missing reference diagnostics with actionable examples and bounded output. Preserve ordinary graph responses, existing pagination and no extra compilation cost by default. Report unavailable compilations clearly. Honor cancellation, workspace synchronization and established analyzer isolation. Cover healthy, broken (including missing core types), missing references and invalid options. Own project graph handler and helpers, compilation report and tests.
