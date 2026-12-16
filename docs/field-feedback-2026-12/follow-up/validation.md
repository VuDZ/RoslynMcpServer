# Validation of the 1.7.5 follow-up

[Task index](README.md) · Accepted locally on 2026-12-16. The PR workflow checks the pushed revision on Windows, Ubuntu and macOS ARM64.

## Release checks on Windows

The connected server identified itself as 1.7.4 at c96028a after reconnection. It ran the Release build, focused tests and SourceStructure through Roslyn MCP. Separate stdio sessions on the newly built server ran the main and lifecycle suites and public tool checks. Its assembly version was 1.7.5.0 and its module version ID was 3752f63f-12a9-42ea-a6d9-23a76a25d00a. The build preceded the branch commit, so its informational version carried the base revision.

| Check | Result |
| --- | --- |
| RoslynMcpServer.sln | Build succeeded |
| Focused workspace, navigation, search and tool catalog tests | 206 passed |
| SourceStructure | 128 passed |
| Main test project with Category!=AnalyzerLifecycle | 2983 passed |
| Category=AnalyzerLifecycle with ROSLYN_MCP_ANALYZER_LIFECYCLE=1 | 13 passed |

The focused and structural checks overlap the main suite. MCP truncated the verbose process output after capturing the main suite totals. All reported tests passed. The first integration build caught outdated search test calls. The initial catalog checks caught a description budget overrun and changed serialized sizes. After clarifying the tool descriptions, the measured full and lite payloads were 47,826 and 21,073 bytes. The budgets stayed unchanged.

## Independent review and public MCP checks

- Review of reference grouping led to per-group project labels, including same-name projects and filtered receivers. A wrong-arity call originally counted as a usage. A public MCP check now returns the valid call and `nameof` in searches by name and position, excluding the CS1501 candidate.
- On a two-project solution with one shared external C# file, managed search and ripgrep each returned the two text matches once. Neither included a neighboring source. An explicit directory excluded the external link. The case-sensitive negative query, clamped limit, file-as-directory guidance and directory depth checks passed.
- The same example included a receiver with a missing type. Positional lookup on the identifier produced a binding diagnostic. The valid extension call resolved to its declaration. Both reference tools listed one site with both projects. A declaration lookup grouped two symbols into one entry.
- Search review covered missing roots, linked paths that became directories, timeouts and incomplete coverage. RF-002 adds traversal and read measurements. The original isolated filesystem and its concurrent load were unavailable, so no change in throughput is claimed.
- An SDK project missing a project reference reported an incomplete graph. Local definitions remained available. Changing an existing SVG appeared in server info without a repeated membership warning after reconciliation. Workspace review verified conservative cache invalidation and stronger event precedence. The watcher event does not establish a filesystem provider or cause.
- On this repository's solution the built server loaded five projects, found SourcePositionHelper, listed references to ResolveSymbolInDocumentAsync, searched the project, listed the first directory level and returned help for positional navigation.
