# P1. Show diagnostics for linked files

[Tasks](README.md) · Accepted locally on 2026-12-17. [Validation](validation.md)

For get_diagnostics_for_file, add optional project by exact name or project file path. Without it, show diagnostics for every containing C# project of a linked file, clearly attributed per project, with per-project line activity and symbols when line is requested. Preserve single-file, single-project behavior. Explicit selection must return only the chosen context. Validate unknown, ambiguous and non-member projects. Cover warnings visible only in the second project, clean cases, line activity and selections. Own the file diagnostics handler, focused tests and shared LinkedDocumentSelector under Services/Navigation. Use it with navigation. No changes to the project graph.
