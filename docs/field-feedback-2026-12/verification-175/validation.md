# Local validation of the 1.7.5 follow-up

[Tasks](README.md) · [Field findings](field-findings.md) · 2026-12-17

Accepted locally on Windows. The branch starts at 8894d88 and keeps the existing search optimizations. No version change, publication or remote CI run is part of this acceptance.

## Build and tests

The coordinator used `run_dotnet_build` on `RoslynMcpServer.sln` and `run_test_by_filter` against the Release test project with no rebuild or restore. The Release build succeeded with .NET SDK 11.0.100.

| Check | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Search, navigation, project graph, help, logging and usage regressions | 465 | 0 | 0 |
| All SourceStructure tests | 128 | 0 | 0 |
| Category!=AnalyzerLifecycle | 3082 | 0 | 0 |
| Category=AnalyzerLifecycle with ROSLYN_MCP_ANALYZER_LIFECYCLE=1 | 13 | 0 | 0 |

Focused and structural tests overlap the main run. Counts use TRX totals. MCP truncated the verbose process output for the main run after capturing the totals. Earlier integration builds caught a formatter visibility issue and incomplete edits. The initial size assertions flagged changed schemas. Final minified catalog sizes are 48,612 bytes for 55 full tools and 21,130 bytes for 16 lite tools, within the original limits.

## Public MCP checks

An isolated stdio process ran the worktree Release DLL. Before commit its informational version was 1.7.5+8894d88, module ID `54d879b0-8ea4-4661-96fd-904f8d8aa331`. The installed baseline at the same commit had a different module ID, `0ed3f00f-49c1-4518-8fca-4a351512b072`. The external report used 1.7.5+d00e782.

- The repository solution loaded five projects. `get_project_graph` kept the overview and found three direct dependents for the server. Selecting by name and path yielded consecutive pages. A separate three-project solution showed the correct consumer, linked document and metadata references.
- `find_implementations` found 14 direct implementations of the sample plugin contract. With two projects compiling the same synthetic source, a direct query found one child interface. A transitive query added one class. Both listed the contributing projects.
- `get_diagnostics_for_file` reported the same linked line inactive in one project and active in the other, including a file-local define. A disabled lookup explained conditional compilation. `find_symbol_references` found the two bound calls among four text matches. A separate build confirmed navigation to a referenced library's extension and excluded a call under an inactive directive.
- Both managed and ripgrep searches counted 1609 matching lines for the case-sensitive literal `public ` under `src`. With a listing limit of one, two synthetic files yielded 630 matching lines with case sensitivity and 632 without. Repeated matches on one line counted once. All 20 pipelined requests returned the expected ID, pattern, scope and count.
- Seven missing linked files gave three path examples, one error group totaling seven, partial counts, a scan ID and separate elapsed, traversal and read times. The result is a lower bound. Timeout tests used controlled clocks.
- `get_class_skeleton` kept region boundaries around members, imports, assembly attributes and both forms of namespace. `get_code_skeleton` returned 20 then 3 distinct files with no gaps.
- In an isolated log directory, repeated filtered calls via `read_log_tail` and `tail_tool_log` grew from 2 to 15 matches on the baseline and from 2 to 30 with full logging. On the changed server all four reads in each mode returned exactly one original event. A missing filter stayed absent. The generic `get_file_content` reader encountered the active writer's file lock, so the log-specific tools verified the active file.

## Review and scope

Independent review accepted the implementation lookup after disambiguating projects with identical names. Review also caught region ordering around imports and assembly attributes. Both corrections have regressions and were rechecked. Separate reviews covered preprocessor diagnostics, count-only search, failure and timing summaries, the project graph, logging and tool documentation. Git supplied line diffs because `get_changed_files` supplies the file inventory only.

This evidence covers local behavior. It does not establish a cause for the field compiler diagnostics, prove a loss of bound references, or measure performance on the external filesystem. The client can still see historical copies already present in an existing log.
