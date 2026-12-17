# Validation of linked contexts and compilation health

[Tasks](README.md) · Accepted locally on 2026-12-17.

## Scope

All four tasks received independent review. This Windows validation covers the production search optimizations, the [earlier field fixes](../verification-175/README.md) and the project-aware tools. Experimental indexes, benchmarks, measurements and research tasks stay on the search branch.

## Release verification

The coordinator built `RoslynMcpServer.sln` in Release using `run_dotnet_build` and .NET SDK 11.0.100. The following `run_test_by_filter` runs used the Release test project without rebuilding or restoring.

| Check | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Focused navigation, project graph, compilation, catalog, search and logging | 457 | 0 | 0 |
| SourceStructure | 128 | 0 | 0 |
| Category!=AnalyzerLifecycle | 3104 | 0 | 0 |
| Category=AnalyzerLifecycle with ROSLYN_MCP_ANALYZER_LIFECYCLE=1 | 13 | 0 | 0 |

The first two rows overlap the main suite. The first full run flagged an unsynchronized solution getter near a compilation query. The handler now separates graph-only access from synchronized compilation access. The existing inventory check remains unchanged. MCP truncated the verbose console capture, and the complete TRX totals are shown above. Catalog tests caught changed schema sizes and the text budget. Removing redundant descriptions and restoring the exact identifier guidance kept the original limits. The final minified payloads contain 55 full tools in 48,988 bytes and 16 lite tools in 21,341 bytes. Git supplied line diffs alongside the MCP changed-file inventory.

## Live MCP checks

Before committing, `get_mcp_server_info` identified the isolated worktree DLL as 1.7.6.0 with module ID `3fe7c20b-43c1-4063-bd83-98654b2e0db7`. The installed 1.7.5 process was left untouched.

- The repository solution loaded five projects. File and position queries for `IRoslynMcpPlugin` found one definition and 27 references. The server project's compiler report showed zero errors and zero warnings.
- A two-project solution built successfully with a warning active only in the second project. Both navigation tools selected the active project for opposite conditional branches. They requested an explicit project when one shared call had two different targets. Name and path selection returned the intended definitions and reference sets. The file query showed CS1030 only in the affected project and accepted an explicit selector.
- Two independent `Demo.Driver.Execute` methods with one shared caller and one caller each produced two groups with two locations each. Both reference tools preserved the distinction across a page boundary. Review caught a duplicate when a linked partial type had an extra part in one project. After the fix, queries for the type and its method produced one group with three locations in each tool. Re-review accepted the correction.
- With framework references intentionally absent, the opt-in graph report counted six errors including four CS0518 occurrences, named missing core types including System.Boolean, and surfaced CS0246. Saving a broken and then repaired file changed a second compilation report from zero errors to one and back to zero without reloading. The summary describes compiler diagnostics in the loaded workspace. It does not prove a full build succeeded or explain the original field machine's configuration. Long paths are shortened independently to preserve the example message and coordinates.
- The managed engine and real ripgrep agreed on 630 case-sensitive and 632 case-insensitive matching lines with a listing limit of one. Twenty pipelined requests retained their IDs, scopes and counts. Four filtered log reads returned one original event each in both compact and full logging modes.
