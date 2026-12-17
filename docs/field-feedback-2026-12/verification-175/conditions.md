# Compilation context at a file position

[Task index](README.md) · RF-057, preprocessor request

Accepted locally on 2026-12-17. [Validation](validation.md)

Expose active preprocessor symbols and whether a specified file line is active for each containing project using the loaded Roslyn trees. Include file-local directives when describing the state at a line, linked files with different defines, and disabled regions. Provide an actionable position diagnostic when lookup targets disabled code. Do not bind a disabled identifier to enclosing code. Do not treat text occurrences as semantic references. Cover active and inactive lines, local defines, linked contexts, validation and missing workspace. Own the get_diagnostics_for_file handler (optional line, preserve default behavior), source-position resolution, relevant helpers and dedicated tests.
