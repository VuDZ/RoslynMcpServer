# Field feedback validation

Accepted locally on 2026-12-15 after independent review of [search](search.md), [workspace reporting](workspace.md) and [navigation](navigation.md). The [pull request CI matrix](https://github.com/VuDZ/RoslynMcpServer/actions/workflows/ci.yml?query=branch%3Aprivate%2Ffield-feedback-reliability) is a separate merge condition.

## Release verification on Windows

The solution built with SDK 11.0.100. Counts below overlap. All reported tests passed without skips.

| Check | Passed |
| --- | ---: |
| Focused regression tests | 344 |
| SourceStructure | 128 |
| Main project, `Category!=AnalyzerLifecycle` | 2940 |
| `Category=AnalyzerLifecycle` with `ROSLYN_MCP_ANALYZER_LIFECYCLE=1` | 13 |

The connected MCP 1.7.2 ran the Release build and the first three test selections. Its test schema lacks the environment argument. The locally built server ran the lifecycle selection over MCP stdio. The full catalog measured 48,018 bytes for 55 tools and lite measured 21,204 for 16. Existing size budgets and structural analysis limits are unchanged.

## Public MCP checks

The Release server identified itself as 1.7.4, module `31618251-68e0-4794-8b4b-fb01680cb31d`. The workspace probe required access to the MSBuild host pipe outside the sandbox.

- In the repository's SourceStructure directory, cs, .cs and *.cs matched the same two known classes in 29 files. A bad filename filter was rejected. Searches distinguished zero eligible files, no hits and a capped result. A mixed-case extension list also found the expected file with ripgrep.
- With a byte-range lock on one temporary file, managed search reported a partial result and kept a match from the other file.
- A temporary SDK project with a missing project reference returned an incomplete graph report. Semantic lookup still found the local class. Adding a Markdown file in the project produced a membership warning with its path and event in server info. Reload cleared the warning.
- The repository solution loaded five projects. Kind filtering found SolutionManager as a type and excluded it as an event. The method tool reported overloads and accepted the selected identifier line. A long preview provided its restart line and the skeleton scan included test sources only when requested.

## Review

Independent reviewers accepted the fixes after checking case-insensitive extension matching in ripgrep, end-of-file preview boundaries, warning text, deletion and rename attribution and stable ordering across synchronization. An earlier run failed when plugin host initialization raced with workspace test cleanup of the process working directory. A dedicated nonparallel collection isolates the five fixtures that mutate it. Regression tests cover the original mid-read failure with a throwing iterator. The external virtual filesystem and the original large solution were unavailable.
