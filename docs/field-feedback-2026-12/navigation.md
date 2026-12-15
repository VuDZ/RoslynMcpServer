# File previews and source navigation

Accepted locally on 2026-12-15. Tasks 5–7 cover preview ranges, declaration grouping and filters, overload selection and test directory scans. [Validation](validation.md)

### 5. Show the actual preview range (RF-015)

Make truncation prominent before long output. Report actual lines shown, how to continue with read_file_range, and partial-line cases without reading to EOF for a total. Preserve complete small files and bounded reads. Cover character and line limits, CRLF and long lines.

### 6. Disambiguate declarations (RF-009, RF-010)

Show symbol kind and project context. Group identical physical declarations across projects while preserving distinct symbols, positions, project contexts, partial declarations and pagination. Offer an optional kind filter for solution-wide name lookup with validation. Test a type/property collision and linked source.

### 7. Select overloads and include test directories (RF-012, RF-016)

Offer an optional declaration line selector for get_method_body and make ambiguous choices explicit while keeping existing unambiguous calls working. Allow get_code_skeleton to include Test/Tests directories explicitly without changing the existing default or excluding direct file reads. Keep bin/obj exclusions. Test valid, missing and ambiguous selectors and directory behavior.

Scope includes RoslynTools, FileContentPreview, NavigationTools, skeleton and method handlers, supporting types and related tests. Coordinate shared files before editing.
