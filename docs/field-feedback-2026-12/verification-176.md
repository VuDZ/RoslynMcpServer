# Follow-up on 1.7.6

[December feedback](README.md) · [Local validation](#local-validation)

Accepted locally on 2026-12-23 for directory exclusion scope and attribute binding diagnostics.

RF-063 and RF-064 were reported against `1.7.6+ec882ef`. The branch starts at `main` (`bec8590`). The results below use synthetic sources. The original 138-project solution was unavailable.

## RF-063 — Directory exclusions

Plain names still match at any depth. Prefix a name with `./` to skip only direct children of each search root. The managed walk reports how many directories the caller's filter pruned, without enumerating their contents. It counts excluded external linked files separately, once per physical path. Built-in and Git exclusions do not inflate the directory count.

## RF-064 — Attribute references

A positional query that cannot bind an identifier reports the Roslyn candidate reason when present and up to five distinct compiler error codes at that token. Reference searches for attribute types and constructors explain how a missing reference to `System.Attribute` can hide applications even if arguments bind. This advisory does not diagnose a particular project. Unbound candidates stay out of reference totals.

## Local validation

Windows, .NET SDK 11.0.100. The connected server reported `1.7.6+0421feb` and lacked `countOnly`. It ran `run_dotnet_build` and `run_test_by_filter` in Release. An isolated stdio process ran the changed `1.7.7+bec8590` server. Its module ID was `fc539232-6f37-469a-8cd7-04505ad18ef6`, compared with `c2fcbacd-1f6c-4ccb-8d87-4ec16d290c06` on unmodified main. The sandboxed BuildHost exited with code -1 during pipe setup. The same MCP checks outside the sandbox loaded both five-project solutions.

- The original code failed three focused regression checks. On the final code, the solution build succeeded. All 365 focused tests and all 128 SourceStructure tests passed. The main suite (`Category!=AnalyzerLifecycle`) passed all 3,121 tests with zero failures or skips. MCP truncated the verbose output after capturing totals. The focused and structural checks overlap the main suite. Analyzer lifecycle paths were unchanged.
- Under `src`, `search_code` scanned 377 files without exclusions, 97 with `Services` (one skipped directory) and 377 with `./Services` (zero). The mixed rule `./Properties,Services` kept only the nested `Domain/Properties` match in the synthetic tree. `get_tool_help` documented both forms. Repository navigation resolved the call to `ShouldVisitDirectory` and found 27 references to `IRoslynMcpPlugin`.
- Two libraries compiled the same attribute source. `find_symbol_references` and `find_usages` found both healthy consumers in one group. In a third consumer without framework references, `find_symbol_definition` and positional reference lookup reported `NotAnAttributeType`, `CS0518` and `CS0012`. `get_diagnostics_for_file` identified the missing assembly for `Attribute`. The enum argument still resolved. Restoring framework references alone brought back the third application and constructor lookup.
- As controls for RF-057 and RF-059, one unbound extension call reported `OverloadResolutionFailure` with `CS0012` and `CS0518`. A missing linked version file produced one read error and a lower bound of three matches. After restoring framework references and removing the missing input, both extension calls were found and the search returned three exact matches. These checks do not establish the cause of the original C++/CLI report.
