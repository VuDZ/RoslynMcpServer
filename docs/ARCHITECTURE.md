# RoslynMcpServer architecture and constraints

This document describes the current runtime architecture, its invariants, and the constraints that matter when extending or operating the server. It is implementation guidance, not a list of MCP tool parameters; live schemas and `get_tool_help` remain authoritative for individual tools.

## System context

RoslynMcpServer is a local, stateful MCP server for C# repositories. An MCP client hosts an AI agent, starts the server as a child process, and communicates with it over JSON-RPC on standard input/output.

```mermaid
flowchart LR
    User --> Agent["AI agent in an MCP client"]
    Agent <-->|"MCP / JSON-RPC over stdio"| Host["RoslynMcpServer process"]
    Host --> Catalog["Tool catalog and activation"]
    Catalog --> Tools["MCP tool hosts"]
    Tools --> Workspace["SolutionManager / MSBuildWorkspace"]
    Tools --> Services["Domain services and parsers"]
    Workspace --> Repo["C# solution and files"]
    Services --> Repo
    Services --> DotNet["dotnet / Git child processes"]
    Services --> ILSpy["ILSpy decompiler"]
```

The server exposes capabilities and startup guidance through MCP. The client controls which tools and instructions reach the agent. Repository rules can provide project-specific context, but no additional policy file is required.

## Runtime composition

Startup is intentionally ordered:

1. `Program.cs` registers a process-bitness-compatible MSBuild before Roslyn workspace types are used.
2. Roslyn C# workspace and feature assemblies are force-loaded for MEF discovery.
3. `ROSLYN_MCP_WORKSPACE`, when set, establishes the repository working directory. The publish directory must not become the working directory.
4. The .NET Generic Host configures Serilog, dependency injection, MCP stdio transport, and the selected tool surface.
5. Tool factories and process-wide shared services are registered; tool constructor dependencies are resolved through DI.

Key runtime components:

- `Hosting/McpToolCatalog.cs` is the single source of truth for public tool names, host methods, groups, lite-core membership, and read/write/process classification.
- `Hosting/RoslynMcpServiceCollectionExtensions.cs` builds the MCP host and registers shared services.
- `Hosting/McpToolActivationService.cs` manages process-wide tool activation for `full` and `lite` profiles.
- `Config/` resolves per-user directories and merges server settings.
- `Plugins/` discovers and loads plugins and registers their tools.
- `Tools/*.cs` are protocol adapters: they validate MCP arguments, call services, and format context-bounded responses.
- `Services/` implements workspace, editing, decompilation, process execution, package, test, and project operations. Types sit in `Analyzers/`, `Build/`, `Editing/`, `Navigation/`, `Resolve/`, `Testing/`, and `Workspace/`. Input models stay in `Services/Models/`. Helpers without one of those roles stay in the `Services/` root.
- `Diagnostics/*.cs` parse noisy external output and turn it into actionable MCP responses.
- `Diagnostics/UsageStatistics/` collects local tool and workspace usage.
- [`forks/roslyn-buildhost/`](../forks/roslyn-buildhost/README.md) supplies the .NET BuildHost for design-time project loading.
- `RoslynMcpServer.Tests` references the server project and tests catalogs, parsers, path/SDK handling, workspace synchronization, and tool orchestration.
- [`docs/archive/compact-tools/`](archive/compact-tools/README.md) records the historical implementation epochs for the compact catalog; it is not the operator or contributor architecture reference. See [`docs/README.md`](README.md) for the docs index.
- [`docs/workspace-state-cache/`](workspace-state-cache/README.md) and [`docs/backlog/workspace-load-cache/`](backlog/workspace-load-cache/README.md) record frozen disk-cache research (faster load of large solutions from a saved workspace description). Its code and documents were removed from `main` and are kept under the `archive/research-workspace-state-cache` tag; nothing of it is shipped behavior.

The solution contains the server, `RoslynMcpServer.Tests`, `RoslynMcpServer.LifecycleTestHost`, the structural-test `DeadlockWitnessHost`, and the `RoslynMcpPlugin` sample. The main tests reference the server and these supporting projects; the lifecycle host and plugin sample also reference the server.

## Tool surface

The tool surface is catalog-driven at method granularity. Registration must not be duplicated in a parallel `WithTools<T>()` list.

- `full` is the default and registers every public tool.
- `lite` starts with the `core` group, including semantic declaration and usage search and disk text search (`search_code`).
- Additional groups can be selected at startup with `ROSLYN_MCP_TOOL_GROUPS`.
- `enable_tool_group` can append a group to the live process and emits one `tools/list_changed` notification for a real change.
- Runtime disable is not supported.

`McpToolHelpCatalog.BuildServerInstructions` uses the resolved startup surface. It names the `navigation` tools only when registered at startup. The instructions stay fixed for the session. `list_tool_groups` and `get_tool_help` report the current activation state.

`McpRuntimeToolCollection` batches additions because `TryAdd` raises a change event per tool. It wraps the inserts in the SDK `DeferChangedEvents` scope so a group enablement raises one notification. An MCP SDK upgrade must still verify this class and its integration tests.

The current host is stdio and effectively has one MCP session per process. `SolutionManager`, tool activation, and the runtime tool collection are process-wide singletons. Reusing this registration unchanged in a future HTTP or multi-session host would leak workspace and activation state across sessions.

## Workspace lifecycle

`SolutionManager` owns the active `MSBuildWorkspace`, loaded `Solution`, load properties, and disk watcher.

1. `load_workspace` keeps one `.sln`, `.slnx`, or `.csproj` workspace **in process**, keyed by path, MSBuild configuration, platform, and target framework. A different key disposes the previous workspace and opens a new one. The workspace lives for at most the MCP process lifetime. [Frozen disk cache research](workspace-state-cache/README.md)
2. Semantic tools consume the current in-memory Roslyn snapshot.
3. Saved changes are queued by `FileSystemWatcher` from the loaded input map. Project directories are recursive. A linked file or a walk-up props/targets/`global.json` outside those directories is a non-recursive watch on that file's directory. A directory covered by a started recursive watcher gets no watcher of its own, and NuGet package folders from `project.assets.json` plus `sdk`/`packs`/`shared` of the dotnet root are treated as immutable and not watched; on Linux each watcher is an inotify instance ([disk-watcher-inotify](disk-watcher-inotify/README.md)). `search_code` roots stay the loaded workspace directory plus project directories. A user `.cs` is read once and applied with `WithDocumentText` to every document of that path. An additional file or analyzer config that is already a document, and is not also an evaluation input, is read once and applied on the published snapshot with `WithAdditionalDocumentText` or `WithAnalyzerConfigDocumentText`. That replacement does not go through `TryApplyChanges`. XAML, resx, and Razor stay recorded by role and are not text-synced. A new or deleted non-C# file does not add or remove a document. A new or deleted `.cs` does not change `Solution` membership; the project graph is marked composition-stale and the next `load_workspace` reopens (MSBuild decides globs). A changed solution output assembly counts as an input edit for projects that reference it as a metadata file outside the project-reference graph (see below). History: [`docs/archive/project-input-watching/`](archive/project-input-watching/README.md).
4. Server-initiated Roslyn edits are written asynchronously to disk and applied back to the workspace.
5. `reset_workspace` disposes the workspace and clears workspace caches. The rapid TIA session baseline survives reset and reload of the same solution; loading another solution or restarting the server starts a new baseline.

Important consistency rules:

- Unsaved editor buffers are invisible; only content written to disk reaches the server.
- Changes to `.csproj`, `.sln`, `.slnx`, or `Directory.Build.*` mark the project graph stale. Source text can still synchronize, but references, compile globs, and generated files require `load_workspace` again, or `reset_workspace` followed by `load_workspace`. A WPF markup compile creates and deletes `{ProjectName}_{random}_wpftmp.csproj` beside the real project; that name does not mark the graph stale unless the path is a loaded project. A real project-file change during the same build still does. Watcher overflow is a separate path: it asks for a full re-read and can mark composition stale on the next flush. History: [`docs/archive/wpf-temporary-project-watching/`](archive/wpf-temporary-project-watching/README.md).
- Relative file paths are resolved against the loaded workspace directory. Before a workspace is loaded they fall back to the process working directory.
- Workspace loads hold the semaphore through MSBuild evaluation, optional analyzer preparation, and publication. Semantic readers wait for the same semaphore and take the published snapshot. The asynchronous readers support cancellation while waiting. The synchronous `GetSanitizedPublishedSolution()` used for analyzer-search retries blocks the calling thread until the semaphore is available. It remains public for compatibility with plugins that call it through the workspace API. Plugins should use the asynchronous readers for ordinary semantic requests.
- The file watcher ignores build/VCS directories as a background filter. An explicit input inside one of those trees is still classified by role. An own write is reported from the bytes that were saved, including the BOM. A later read that matches those bytes does not add another input revision. An external edit that does not match stays dirty. `PullInputSnapshot` returns that state and does not clear it. A semantic flush does not clear it either. Watcher overflow, a failed watch, a directory rename inside a project directory, or an unconfirmed other target framework marks coverage unknown. Re-reading known documents or clearing the queue does not make that coverage complete. A missing callback is not proof that nothing changed. Live semantic reads trust the watcher between confirmations: `load_workspace`, or a flush of a change the watcher delivered. The server does not hash inputs on each semantic call and does not label the snapshot `freshness=unknown`. Standing coverage gaps do not by themselves refuse a read.
  - Checking every file on each call would repeat workspace-wide I/O. Scheduled checks would leave missed changes invisible until the next pass, with the interval and I/O budget still undecided. A `freshness=unknown` label would identify an unverified snapshot, while the missed event would remain undetected. Rejecting reads whenever coverage is unknown would block normal reads even after a successful load, since imports, restore inputs, and custom tasks can leave standing coverage gaps. [Watcher policy decision history](https://github.com/VuDZ/RoslynMcpServer/blob/archive/research-workspace-state-cache/docs/backlog/workspace-load-cache/epoch-3-live-consistency/spec.md)
- A repo-wide `Directory.Build.props` that overrides `OutputPath` (e.g. into a shared `artifacts` folder instead of the SDK default `bin\{Configuration}\{TFM}\`) is honored by MSBuildWorkspace design-time evaluation for `Project.OutputFilePath` / `CompilationOutputInfo`, but an analyzer/generator project referenced via `OutputItemType="Analyzer"` can still end up with a stale or missing `AnalyzerReference.FullPath` if that DLL was built to a different location than the one the referencing project's design-time evaluation resolved, silently disabling source generation for the referencing project. `load_workspace`'s optional `logProjectOutputDiagnostics` flag (`Services/Workspace/ProjectOutputDiagnosticsLogger.cs`) logs each project's resolved output/generated-file paths and each `AnalyzerReference`'s existence/timestamp to the MCP server log to make this diagnosable without instrumenting MSBuild itself. It only reports facts; it does not change resolution or fix stale analyzer references.
- The fix for the case above is `load_workspace`'s optional `shadowCopyInSolutionAnalyzers` flag (`Services/Analyzers/AnalyzerReferenceShadowCopier.cs`): for every `AnalyzerReference` whose complete load-session provenance exact-joins it to one loaded in-solution project (filename/`AssemblyName` similarity is not evidence), it copies that project's own resolved output (`CompilationOutputInfo.AssemblyPath` / `OutputFilePath`) into an immutable content-hashed generation under `v2-main-only/` in a private per-solution shadow root (OS temp). v1.3.5 used last-write-time directory names and recopied on document edit; v1.3.6 prepares at load/enable/explicit refresh only and reapplies an in-memory original↔shadow mapping with no analyzer file I/O. Loading happens through `Services/Analyzers/InProcessAnalyzerAssemblyLoader.cs`, a process-lifetime public-API-only `IAnalyzerAssemblyLoader` owned by `SolutionManager`. v1.3.7 (epoch 3) chose **restart-required** for same-identity generator updates: cached load and `reset_workspace` prepare new files but refuse in-process execution with an explicit restart action; a new MCP process runs V2. Supported dependency policy is **main-only** — private helpers are refused, not copied from output and not resolved by first-match simple name. `reset_workspace` does not unload CLR assemblies. This also solves the second half of the pitfall: the MCP process only ever locks the shadow copy, never the analyzer project's real build output, so a later `dotnet build` of that project does not fail with `MSB3027`. Removal condition: drop this workaround if Roslyn ships a public non-locking analyzer loader, or if MSBuildWorkspace's own `AnalyzerReference` resolution is fixed to honor a referenced project's actual `OutputPath`.
  - **Costly pitfall found and fixed during implementation (do not reintroduce):** the rewritten solution must never be pushed into the real `MSBuildWorkspace` via `Workspace.TryApplyChanges`. `MSBuildWorkspace` supports `ApplyChangesKind.AddAnalyzerReference`/`RemoveAnalyzerReference` by editing the backing `.csproj` on disk. Confirmed against the `LOCAL_ROOT/GenRepro` repro: calling `TryApplyChanges` (a) injected a machine-/session-specific temp shadow path as a new literal `<Analyzer Include=...>` MSBuild item into the real `Consumer.csproj`, and (b) could not remove the original `ProjectReference OutputItemType="Analyzer"` reference — it is synthesized by MSBuild from the `ProjectReference`, not a literal `<Analyzer>` item the project-file writer knows how to delete — so both ended up active and the generator ran twice, producing `CS0102`/`CS0111` duplicate-member errors on the very next real `dotnet build`. `SolutionManager` therefore keeps the rewrite purely in-memory. `ShadowCopyInSolutionAnalyzerReferencesAsync` prepares immutable generations and stores a session mapping. `GetCurrentSolution()` returns only the stored `_solution` snapshot (no raw `workspace.CurrentSolution` fallback); it does **not** recopy analyzer files or recompute the overlay. Document edit, watcher flush, and post-apply call `PublishInMemorySolution`, which reapplies the mapping (when execution is permitted) and the epoch-3 binding gate onto `workspace.CurrentSolution` with no analyzer file I/O. Same-identity in-process refresh strips in-solution analyzer refs before compilation so stale V1 cannot run. Semantic readers use `GetPublishedSolutionAsync` / `FindDocumentAsync` (published `_solution` only). All production writes go through one workspace write boundary (v1.3.8, freshness gate v1.3.16): preflight of the operation's session/mapping **and** write-base freshness (`stale-base` / `stale-publication` / `unknown-operation-context`; A4-09/A4-12 closed in product), exact inverse of known original↔shadow replacements (not a whole-list wipe), persist, `TryApplyChanges`, reconciliation of texts that actually reached disk, then publish the prepared mapping with no analyzer file I/O. Unsupported or stale analyzer diffs and stale write bases are rejected before any server write. See [v3 S2 acceptance](archive/analyzer-shadow-copy-improvements/v3/s2-acceptance.md).
  - **Known, separate Roslyn limitation (not fixed by this workaround):** `SymbolFinder.FindDeclarationsAsync`/`FindSourceDeclarationsAsync` (used by `find_symbol_definition`) never searches source-generated documents at all — confirmed [by design and closed](https://github.com/dotnet/roslyn/issues/63375) by the Roslyn team ("all these systems work off of indices cached for real documents... no bandwidth or desire to update them for SG scenarios"). So `find_symbol_definition` on a generator-emitted type name returns "not found" even with `shadowCopyInSolutionAnalyzers` correctly applied, while `get_diagnostics_for_file` / semantic-model-based tools on a file that *references* the generated type correctly see it (no `CS0103`). `find_symbol_references` still works once a usage site is known, since it builds the symbol from a real document's semantic model, not from `SymbolFinder`'s name-based declaration search.
  - Full history of this investigation — MVP repro, v1.3.4 disk corruption, v1.3.5 in-memory overlay, v1.3.6 immutable mapping, v1.3.8 write boundary — is in [`docs/archive/analyzer-shadow-copy/`](archive/analyzer-shadow-copy/README.md) and [`docs/archive/analyzer-shadow-copy-improvements/v2/`](archive/analyzer-shadow-copy-improvements/v2/README.md). Read it before changing this area again.
- `shadowCopyInSolutionAnalyzers` is opt-in and is never inferred by the server or client. When enabled, load/refresh prepares content-hashed generations under the OS temp directory. `AnalyzerShadowMapping.Apply` is a pure `Solution` transform over a ready mapping — it is not the copier. Document synchronization reapplies that mapping without analyzer I/O. Activation is session-sticky: cached `false`/omitted does not disable or refresh an already-active overlay; turn it off with `reset_workspace` then load without the flag (another load key/graph reopen also starts without the old overlay). After a generator rebuild with the same assembly identity, restart the MCP process — `reset_workspace` does not unload CLR assemblies. A missing, Failed, Incomplete, or other-session provenance capture withholds the semantic snapshot (`Unavailable`, `_solution` null); cached `true` does not repair it — recovery is `reset_workspace` then a new load (CLR is still not unloaded). After a failed opt-in, raw workspace may keep original analyzer refs for persistence; that is not permission to publish or execute them. Admission (NoOverlay / AllowedMapping / Banned) survives edit, flush, reconciliation, cancel, and cached `false`. Mixed prepare decides every confirmed overlay ref; a failed confirmed ref is never left on the real path because another prepare succeeded. An inaccessible original `AnalyzerReference` path is **skip** (U-ARB-01, v1.3.21): `access_failure`, not missing, not rewritten from a confirmed project output, and not a whole-snapshot fail-closed. The load summary says so. Rewrite or fail-closed remain documented alternatives and may replace skip after real-repo evidence — see [u-arb-01-inaccessible-skip.md](archive/analyzer-shadow-copy-improvements/v2/u-arb-01-inaccessible-skip.md). Source-output access failure is a separate prepare failure. Layout namespace is `v2-main-only`; a future dependency-set policy would use a different namespace. Timestamp directories from v1.3.5 are not migrated in place. Published generations have no automatic GC and are not deleted on workspace clear; operator cleanup requires every owning process to have stopped and the path to sit under the known cache parent. Historical v1.3.4 `.csproj` corruption is not auto-repaired. See [v3 S3](archive/analyzer-shadow-copy-improvements/v3/s3-acceptance.md), [S4](archive/analyzer-shadow-copy-improvements/v3/s4-acceptance.md), [S5](archive/analyzer-shadow-copy-improvements/v3/s5-acceptance.md).
- U-ARB-04 is shipped in v1.3.14: `LoadWorkspace` routes physical load/cache lookup, optional prepare, execution gate, and final publication through one `SolutionManager.LoadAndPrepareAsync` acquisition. Production semantic readers use serialized published-snapshot accessors (or `FindDocumentAsync`, which uses the same lock) and never fall back to raw `workspace.CurrentSolution`. `GetCurrentSolution()` returns only the published `_solution`. A deterministic seam between physical load and prepare proves that a semantic request waits and then compiles the shadow path; new-session prepare failure/cancellation is fail-closed and stays fail-closed across later mutation (v3 S3). A no-overlay semantic operation completed before later enablement remains subject to the restart-required identity gate. See the [implementation acceptance](archive/analyzer-shadow-copy-improvements/v2/u-arb-04-implementation-acceptance.md).
- CodeAction / semantic rename persist through the same write boundary. An unsupported or stale analyzer-reference diff is rejected **before** any server write (exact inverse of known overlay replacements only — not a silent whole-list wipe). If only some files are saved, the tool reply is not full success: it reports Status, Reason, and the known saved paths.
- Path resolution (`ResolvePathAgainstWorkspace`) and the anti-lock shadow-copy workaround are independent. Fixing one does not remove the other. `find_symbol_definition` by generated type name is a Roslyn declaration-search limitation, not evidence that generation or the semantic model failed.
- A working-set value above 1.5 GB produces a warning, not a memory limit or eviction policy.

### Design-time project loading

`MSBuildWorkspace` runs design-time project builds in a separate BuildHost process. The server ships its fork as `BuildHost-netcore` and ships `BuildHost-net472` from the Roslyn package. The fork builds referenced projects first, evaluates upcoming projects on worker threads, and shares SDK resolution across evaluations of the same project. [BuildHost fork](../forks/roslyn-buildhost/README.md)

All three optimizations are on by default, with four evaluation workers. Set `ROSLYN_MCP_BUILDHOST_OPTIMIZATIONS=0` or `buildhost-optimizations` to `false` in `RoslynMcp.jsonc` to disable all three. Set `ROSLYN_MCP_BUILDHOST_EVALUATE_AHEAD_WORKERS` or `buildhost-evaluate-ahead-workers` to control the worker count. Zero workers disables only evaluation ahead. Environment variables take precedence over the corresponding JSON settings.

The build checks that `Microsoft.CodeAnalysis.Workspaces.MSBuild` matches the version used by the fork, currently `5.12.0`. [Upgrading Roslyn](../forks/roslyn-buildhost/README.md#обновление-roslyn)

Documents whose files are missing when the workspace opens get `MissingSourceFileTextLoader` right after `OpenSolutionAsync`/`OpenProjectAsync`, before the first publication. Roslyn retries a missing file six times 200 ms apart and then uses empty text. The loader throws `InvalidDataException` while the file is missing, which Roslyn turns into the same empty text at once, and reads the file normally once it exists. The loader is changed in the raw MSBuildWorkspace through the protected `Workspace.On*TextLoaderChanged` members, called by reflection because MSBuildWorkspace cannot be subclassed. A published snapshot that differed from the workspace only by its loader would reach `TryApplyChanges` as a text change, and MSBuildWorkspace would write the empty text to disk. Documents with existing files keep Roslyn's `FileTextLoader`, which reloads evicted text and retries locked files. If the protected members are missing, loaders stay unchanged and `workspace_missing_source_files` reports `installed: false`. [Missing source files](workspace-load-performance/epoch-0-stage-measurement/task-13-missing-source-files-fast-fail-med.md)

### Search indexes

Roslyn's persistent storage (`SQLitePersistentStorageService`) keeps syntax indexes between processes. The server pins `SQLitePCLRaw.bundle_e_sqlite3` 2.1.11 for the managed SQLite assemblies referenced by Workspaces 5.12.0 and `SQLitePCLRaw.lib.e_sqlite3` 3.53.3 for the native library. `RoslynIndexStorageTests` checks that the managed assemblies match Roslyn's references. The location comes from Roslyn's internal `DefaultPersistentStorageConfiguration`: `LocalApplicationData/Microsoft/VisualStudio/Roslyn/Cache/<exe name>-<path checksum>/<solution file name>-<path checksum>/sqlite3/v2/storage.ide`. A workspace without a solution file path has no storage. Entries are keyed by document checksums, so files changed while the server was off are re-indexed. If storage cannot open, Roslyn deletes the database folder, which is why a server without SQLite from the same path erases the cache. The test assembly deletes the cache folder of its own process when it loads and exits (`RoslynIndexCache`).

After a fresh load publishes its solution, `SolutionManager` starts `SearchIndexPrewarm` in the background: `SymbolFinder.FindSourceDeclarationsAsync` per project with a name no C# or VB declaration can have, so Roslyn checks or builds every document's syntax index and creates no compilation. Later snapshots share the document states, so the indexes serve them. A new load and `ClearWorkspaceAsync` cancel it; it logs one `workspace_search_prewarm` line and never throws. `ROSLYN_MCP_SEARCH_PREWARM=0` turns it off; the test factory turns it off for all tests except `SearchIndexPrewarmTests`. It is not started for the opt-in analyzer shadow-copy path. [Index storage and prewarm measurements](workspace-load-performance/epoch-0-stage-measurement/evidence/task-14-roslyn-index-storage.md)

`WorkspaceDocumentPaths` groups document IDs by normalized full path in the order of the projects and their documents. A direct Roslyn file-path lookup can miss a linked spelling containing `..`, even when another document has the exact path. Source and additional/config document lookups are built independently on first access, with the caller's path comparison. A weak key ties each lookup to its immutable `Solution`. A text-only batch uses the starting IDs throughout the batch and applies each text to the current snapshot. A new snapshot can incur another linear pass on first use.

`get_mcp_server_info` reports observed prewarm progress, document entries, pending sync, TIA preparation and project graph signals. It does not start a load or flush changes. If the workspace lock is busy or publication changes, it omits the detailed snapshot. Prewarm completion does not prove that the persistent SQLite cache is active.

## Main execution paths

### Semantic navigation and diagnostics

Navigation tools use Roslyn symbols and `SymbolFinder`; file diagnostics use a document semantic model. They require a successfully loaded workspace and are preferable to text search for C# declarations, usages, implementations, and call relationships.

### Editing and refactoring

AST tools, code fixes, and semantic rename build a candidate `Solution` with Roslyn syntax APIs, `DocumentEditor`, formatting, and `CodeAction`. Persist goes through `SolutionManager.ApplySolutionChangesToDiskAsync` (the v1.3.8 write boundary): preflight, exact inverse of known overlay analyzer replacements, then disk write and `TryApplyChanges` only on the cleaned candidate — never the overlay `Solution`. Production `TryApplyChanges` exists only inside that boundary. Unsupported or stale analyzer diffs are rejected before any server write; partial persistence reports Status, Reason, and known saved paths. Text replacement and full-file writes exist for non-semantic or headless workflows, but an IDE-native editor remains preferable when its diff review is part of the user workflow.

For ordinary `.cs` writes, `update_file_content` and `apply_patch` preserve an existing BOM. For files without one, `.editorconfig` `charset` takes priority over `sourceEncoding` in `RoslynMcp.jsonc`. With neither setting, a patch with untouched non-ASCII preserves the file's encoding. A complete rewrite also tries to preserve an existing non-ASCII representation and can fall back to UTF-8 with BOM when a single known legacy encoding cannot represent the new text. When these tools add an implicit UTF-8 BOM, the reply explains how to declare an encoding for future files. C# scripts use no BOM so `#!` starts at byte zero. A literal `#:property CodePage=N` in the script takes priority over the declaration.

Explicit writes prepare the byte payload under the workspace lock and pass it to the same atomic persistence step used for registered files. Before a BOM-free write, the server compares UTF-8 validity when non-ASCII text survives and decodes the payload with every known reader. Code pages come from workspace load metadata. An explicit declaration also checks for conflicts with any known explicit `CodePage`. A reload refreshes that metadata. An ordinary build can use a different `CodePage`, so whoever declares the encoding must align the build with it. An existing BOM-free C# source without a loaded project reader or an encoding declaration accepts portable ASCII edits. A patch checks the matched fragments and the whole file's shift sequences. A full replacement of a nonempty file checks the entire original and new text. Full writes to empty files follow the creation rule. An ambiguous edit asks the caller to load the containing solution or declare the encoding.

### Build, test, run, and NuGet

Execution tools start a matching `dotnet` host in the repository working directory. They do not build through `MSBuildWorkspace`.

- Child .NET commands resolve the SDK through the selected `dotnet` host in the command's working directory. They clear inherited IDE/MSBuild overrides and use the verified host-selected SDK when available. Diagnostics distinguish the requested SDK from the resolved SDK.
- Build uses a bounded multi-step probe and structured MSBuild/NuGet parsing. The effective result follows build steps, so a later restore cannot mask a failed build.
- Tests separate the optional compile step from `dotnet test --no-build`. `run_dotnet_test`, `run_specific_test` and `run_test_by_filter` read VSTest totals and failures from the built-in TRX logger. Project and solution runs reconcile the reports with the test tasks and source DLLs recorded in a temporary MSBuild binary log. A DLL run expects the requested assembly. Missing, malformed or unattributed reports cannot establish success. Confirmed filter misses may coexist with passing tests on other targets. Console output supplies diagnostics. The temporary results directory is cleaned after execution, including cancellation and timeout.
- The three test tools validate `environment` against the built-in lifecycle flag and the server's `ROSLYN_MCP_TEST_ENVIRONMENT_ALLOWLIST`. Each call snapshots its overrides and applies them to the child `ProcessStartInfo.Environment` for `dotnet test`, including the pre-resolved SDK and DLL paths. SDK probes, builds, impact analysis and concurrent calls keep their own environments. The inbound RPC logger redacts the map before truncating the preview. Test output may contain values that the test itself prints.
- When `binariesPath` is set, `buildPolicy` chooses the solution-target compile (`auto` or `always` runs `dotnet build <loaded.sln> -t`, then VSTest on `{AssemblyName}.dll` with `--no-build`). `never` starts tests only when the session proof is current. The pull has no input content hashes yet, so `auto` does not skip. One rebuild fits in the same `timeoutSeconds` if inputs move before tests start.
- `get_test_list` discovers tests by scanning loaded Roslyn syntax for xUnit/NUnit/MSTest attributes. It is not VSTest. Optional `projectName` and `nameContains` run before the `maxResults` cap. Unknown or ambiguous `projectName` is an error against the loaded project list, not an empty JSON payload.
- Build reports share `BuildOutputReport`: `includeBuildWarnings=false` hides warning diagnostics before excerpts are limited, while errors (including warnings promoted to errors) remain visible. Successful builds return only a status; SDK/environment metadata is emitted as `Execution context` on failure. Test reports keep test output and show context for failures or unverified results. Both project and DLL pre-test builds honor the warning option. Failure cursors retain the original log, including hidden warnings. `run_dotnet_run` builds separately and starts with `--no-build` inside the same timeout so application output is never warning-filtered. Raw `execute_dotnet_command` uses this report only for an explicit `build` verb.
- `run_dotnet_build` reports coarse MCP `notifications/progress` while a step runs (step label, that step's elapsed — `starting` on a boundary — and the previous exit; no stdout, and the numeric field is elapsed seconds rather than a completion percentage) through the `DotNetCliRunner`/`DotNetBuildProbe` seam. `run_dotnet_test` / `run_specific_test` / `run_test_by_filter` / `run_dotnet_run` use the same reporter: labels `dotnet build` / `dotnet test` / `dotnet run`, 5 s heartbeat, no VSTest/stdout lines. Pre-test compile is not the build probe. It is a heartbeat for a live agent, not a result channel and not a way to extend a host `tools/call` timeout.
- Timeouts and cancellation attempt to kill the complete child-process tree.
- Process output and TRX failure details are bounded before they are returned to protect the agent context window. Multiline assertions keep their head and tail. The VSTest `Build FAILED` / `0 Error(s)` footer after a failed test is stripped from raw-tail diagnostics. Rapid TIA retains its console-based result reader.

These tools execute with the permissions and network access of the MCP process. They are not a sandbox.

<a name="rapid-tia-level-0"></a>

### Rapid TIA

`estimate_affected_tests` is a `core` tool available in both `full` and `lite`. It estimates saved changes since the first publication of the loaded solution in the server session. Project dependencies and syntax-based test selection give the initial plan. Where assembly snapshots permit it, a graph of compiled type dependencies narrows whole projects to VSTest classes. The snapshots and graph live in the session. [Rapid TIA 2 MVP](rapid-tia-2/mvp/README.md) describes the stages and fallback rules.

`SolutionManager` owns `BaselineSession`. Publication fixes the document and assembly inventories and starts capture outside the workspace lock. It reads source syntax and existing assembly outputs without compiling or waiting for search prewarm. Per-document keys preserve physical project, loaded context, logical path and repeated membership across Roslyn ID changes. Hash snapshots contain no Roslyn `Solution`, `Document` or syntax nodes. A write event before commitment or a last-write time after publication makes a pending document unknown. An already known snapshot is never replaced. Reset/reopen cancels capture without waiting, preserves known hashes and freezes the unfinished tail as unknown. A late worker cannot publish into another generation. The captured solution is retained only while that worker is active.

The tool first synchronizes saved edits, then `TestImpactEstimator` compares current C# syntax with the original baseline. Restored known C# and trivia-only changes can be discarded; deleted baseline sources and new sources remain visible. `ProjectImpactMapper` maps significant paths through loaded documents/input roles (new C# uses nearest-project ownership) and transitively expands to dependent test projects. `TestImpactComposer` adds changed/new tests directly and narrows eligible edits to a test class's own roots; helpers, fixtures, ordinary members and unsafe roots still expand projects. Abstract/inherited classes, nested types, non-private static initialization and newly assigned test roles block narrowing. Inheritance protection uses simple base names from baseline and current syntax, without alias resolution or generic arity, and can over-select matching names.

`VstestTestInventory` maps source tests to current concrete runtime owners, including inherited tests and partial classes. `VstestRunPlanner` emits one VSTest plan per project: a union of escaped name-containment filters, class collapse only with a complete inventory, or the whole project. Substring matches may include extra names and parameter rows. The filter budget is 16,000 characters after escaping. Nested and generic names use the measured adapter forms; unmeasured generic identities, unresolved owners and NUnit fixture constructor/source arguments widen to a whole project rather than guessing a name. Inventory is static source analysis, not adapter discovery. MTP is not recognized separately and uses the existing VSTest route; its dedicated plan is deferred task-10.

`AssemblySnapshotSession` refreshes current assemblies that changed on disk for the target frameworks in the loaded workspace. `TestClassNarrower` compares type fingerprints and looks for dependent test classes in both the original and current graphs, preserving a dependency removed by the edit. `depth` selects a cumulative stage: `changed`, `direct`, `di` or `all` (default). The response shows all four class counts and the selected filter when applicable. Missing snapshots, stale outputs or a reason outside C# can keep the project whole. Some filters are only representable at narrower stages, so a broader stage can fall back to the whole project. Empty stages distinguish equal fingerprints from changed types that the graph could not connect to a test class.

Without `run`, the tool estimates using the available assemblies. With `run: true`, it builds each selected project incrementally through `DotNetTestExecutor` and `DotNetCliRunner`, refreshes the snapshots, applies the selected depth and invokes `dotnet test --no-build --no-restore` if there is a selection to run. A failed build skips narrowing for that project. An empty selection skips the test process with outcome `not run`. The test projects of the solution are found once per request, not after each build. If narrowing throws after a successful build, the project runs whole with the error as its reason. An output still older than the edit after the run's own build is reported as an edit during the build, not as a missing build. Configuration, platform and build arguments come from the load session. Timeout is separate for each build and test process. A failure or timeout allows later projects to proceed. MCP cancellation attempts to terminate the active process tree, skips later projects and records outcomes in the server log. The response includes the approximation warning, selected depth, reasons, bounded diagnostics and concrete `Not covered` limitations.

The following limits remain part of the shipped behavior:

- Real watcher/snapshot observation gaps select every current test project and persist across same-solution reload. An ordinary reload instead rescans C# and reports possible missed non-C# edits during its observation window. A non-C# input outside a project watched only by its own directory can disappear without a signal when that directory moves outside the watched tree. Event cost can grow with project count, input-map construction with paths and watched regions, and mass `obj` deletion can raise a gap.
- Known non-C# inputs are not content-compared with baseline. Build products are not change signals: a path whose only input-map roles are a loaded project's output (`OutputFilePath`/`OutputRefFilePath`) and references to it selects neither its producer nor projects that reach the producer through the project graph, because their own inputs are tracked. MSBuildWorkspace turns a HintPath reference to a loaded project's output into a project reference; only a file-reference consumer outside the graph is still selected by the output change. Analyzer references are not in the input map, so a project that loads another project's output only as an analyzer gets no such signal. [Task-12](rapid-tia/epoch-1-project-level/task-12-build-output-signal-med.md) closed the earlier whole-project widening after builds (T09-C1).
- Restore-only inputs (`project.assets.json`, `packages.lock.json`, `nuget.config`) are skipped by this mapper. An unmapped changed path is reported, without an invented owner. Membership/project-reference changes require reload; a graph-file edit selects all test projects until the graph is refreshed.
- Syntax-based test roles can miss alias-based attributes or base names, private static data exposed through other members and types nested in another partial document. The compiled dependency graph can miss types named in strings or configuration. External data, launched processes, source generators and tests reading source files can escape static selection. Required structural checks, the full suite and CI must run independently.

The [task-11 acceptance report](rapid-tia/epoch-1-project-level/task-11-implementation-report.md) links the real-MSBuild lifecycle, edit, filter/run and transport-cancellation scenarios to their source tasks and RED evidence. It does not establish recall or cost on arbitrary solutions.

### External assembly inspection

ILSpy-backed tools resolve an exact assembly file from an explicit path, loaded workspace references, `.deps.json`, NuGet cache, or known BCL package mappings. Fuzzy filename matching is intentionally avoided. That exactness applies to the target assembly only: its dependencies are resolved best-effort. An unresolved dependency does not fail decompilation; its types appear as unknown and the response names the unresolved references. Strict dependency resolution would make whole assemblies unreadable, because packages may reference optional assemblies they do not declare as dependencies (for example, `Microsoft.CodeAnalysis.Workspaces` and SQLitePCLRaw). Full type decompilation has a line limit; large types must be inspected through a skeleton and individual method bodies.

## Diagnostic and observability model

Tools return human-readable Markdown rather than raw compiler or process logs. Parsers classify MSBuild, NuGet, workspace-load, and VSTest output, while fallbacks include bounded head/tail excerpts when a known format cannot be recognized.

`get_mcp_server_info` reports the current server process working set and the number of physical loads that published a nonempty workspace without blocking diagnostics since server start. An incomplete workspace can still answer semantic queries. A cache hit preserves the count. `reset_workspace` clears the loaded workspace and preserves the count.

Serilog writes rolling files under the server's per-user state directory, or `ROSLYN_MCP_LOG_DIR` when set:

- incoming JSON-RPC parameters are omitted by default. Set `MCP_LOG_INCOMING_RPC=full` to include them.
- `MCP_LOG_INCOMING_RPC_MAX_CHARS` limits parameters in detailed mode.
- tool telemetry records outcome metadata by default. Use `ROSLYN_MCP_LOG_TOOL_OUTPUT=full` for response details. Log-tail calls omit returned text even then.
- individual diagnostics can still include sensitive information. See [Privacy](../PRIVACY.md).

Logs can contain repository paths, source fragments, command arguments, and MCP parameters. Do not pass secrets in prompts or tool arguments, and apply normal access controls and retention rules to the log directory. The server does not send product telemetry or workspace contents to a remote service of its own; network use is limited to explicit MCP tool calls that invoke `dotnet` against a configured feed (see [PRIVACY.md](../PRIVACY.md)).

From 1.5.19 the stable roots are `%LOCALAPPDATA%\RoslynMcpServer\` on Windows,
`XDG_CONFIG_HOME/roslyn-mcp` for configuration/plugins and `XDG_STATE_HOME/roslyn-mcp`
for logs/usage on Linux, and `~/Library/Application Support/RoslynMcpServer` on macOS.
`ROSLYN_MCP_HOME` overrides both roots. Config sources merge exe → user → cwd;
plugin discovery checks exe drop-ins → user drop-ins → configured paths → environment,
keeping the first validated ID.

The optional local usage collector is on by default (`ROSLYN_MCP_USAGE=0` disables it).
A bounded queue separates tool/workspace state updates from process probes and disk I/O.
`tool.workspace_read_lock_wait_ms` reports time spent waiting to acquire the workspace
semaphore for semantic reads. `load.lock_wait_ms` measures the load's own wait.
JSONL records include raw workspace paths but no tool arguments/results. A cross-process
lease serializes append and rotation; failures leave sequence gaps and never replace a tool
result. Client identity is captured from legacy initialize or revision 2026-07-28 request
metadata. The analyzer emits per-machine anonymized aggregates, not automatic strategy
decisions. See [usage schema](usage-statistics/schema.md) and [PRIVACY.md](../PRIVACY.md).

## Architectural constraints

The following are invariants, not optional conventions:

1. **MSBuild must be registered first.** Do not touch Roslyn/MSBuild workspace types before `MsBuildBootstrapper.Register()`.
2. **Bitness and SDK selection must agree.** A 64-bit server cannot load an x86 MSBuild. Repository SDK pins belong in `global.json`; child process environment must remain aligned with them.
3. **Cross-targeting needs an inner TFM.** A project evaluated with `TargetFrameworks` can expose an outer build without `Compile`; retry `load_workspace` with one `targetFramework`.
4. **Workspace and CLI state are related but distinct.** `targetFramework` controls Roslyn design-time evaluation and is not inherited by build tools. Configuration/platform and session `buildArgs` have their documented inheritance rules.
5. **Disk is the synchronization boundary.** No editor API supplies unsaved buffers to the server.
6. **Project graph changes require reload.** Incremental `.cs` synchronization cannot update package references, project references, or compile item graphs.
7. **The current state model is single-session.** Do not expose the singleton registrations through a multi-user transport without introducing per-session workspace and activation scopes.
8. **Tool responses must remain bounded.** New process, search, and decompile features need result caps, cancellation, and concise failure fallbacks.
9. **Public tool metadata has one owner.** Add or change a tool through `McpToolCatalog`, its attributed method/schema, help entry when needed, and catalog tests.
10. **Publishing must stay non-single-file unless dynamic loading is redesigned and verified.** Roslyn, MSBuild BuildHost, analyzers, and MEF discover assemblies at runtime.
11. **Runtime group activation follows the MCP SDK notification contract.** `McpRuntimeToolCollection` batches `TryAdd` through `DeferChangedEvents`. Revalidate that class and its integration tests on package upgrades.
12. **Filesystem/process access is privileged.** The server trusts the client and operating-system identity. Operations have access outside the loaded workspace. Startup plugin paths come from the executable or per-user configuration, their drop-in directories, and `ROSLYN_MCP_PLUGINS`. A separate working-directory config can supply ordinary settings.
13. **Roslyn package upgrades require checking version-sensitive integration points.** Before accepting an upgrade of any `Microsoft.CodeAnalysis.*` package, verify each integration point and run the tests listed in the checklist. [Roslyn upgrade checklist](../forks/roslyn-buildhost/README.md#обновление-roslyn)

## Extending the server

Плагин — отдельный способ расширения сервера. Его инструменты не добавляются
в `McpToolCatalog`, а получают тот же `SolutionManager`, что и встроенные
инструменты. Подключение и разработка описаны в
[руководстве рядом с примером](../samples/RoslynMcpPlugin/README.md),
контракт реализации — в [docs/archive/mcp-plugins/v2/README.md](archive/mcp-plugins/v2/README.md).

For a new or changed built-in MCP tool:

1. Keep protocol validation and response formatting in the appropriate `Tools` host.
2. Put reusable behavior in `Services` or output classification in `Diagnostics`.
3. Add the `[McpServerTool]` and `[Description]` metadata with accurate prerequisites, side effects, defaults, and limits.
4. Add the tool once to `McpToolCatalog` with the correct group and classification.
5. Register new constructor dependencies in `RoslynMcpServiceCollectionExtensions`; do not construct heavyweight services inside tools.
6. Add focused xUnit coverage for the service/parser and catalog or activation behavior.
7. Update the [tool reference](tools.md), [changelog](../CHANGELOG.md) and startup guidance when the corresponding behavior changes.
8. Build and test through the MCP tools. For a shippable behavior change, apply the repository versioning and publish/reload procedure.

Prefer cancellation-aware async I/O, minimal diffs, and deterministic helper logic. New long-running operations need an explicit budget and a context-safe response shape.

## Deployment and compatibility

The executable targets .NET 11 and is published self-contained for the RIDs declared in [`RoslynMcpServer.csproj`](../src/RoslynMcpServer/RoslynMcpServer.csproj). Release workflows target `win-x64`, `linux-x64` and `osx-arm64`, each in self-contained and framework-dependent form. See [platform validation](github-releases/README.md) and the [.NET 11 host hardware requirements](https://learn.microsoft.com/dotnet/core/compatibility/jit/11/minimum-hardware-requirements). Other declared RIDs remain unsupported. `PublishReadyToRun` is enabled and `PublishSingleFile` is disabled. The server uses server GC. In the .NET 10 measurement on Roslyn.slnx, workstation GC collected every 48 MB of gen0 and promoted the retained syntax trees each time, with about 200 gen1 collections and 8 s of pauses per first search. With server GC the pauses were 2 s, and load plus first search took 18% less, for 14–19% more working set ([task-12](workspace-load-performance/epoch-0-stage-measurement/evidence/task-12-server-gc-first-search.md)). `DOTNET_gcServer=0` in the server's environment restores workstation GC without a rebuild. Each `workspace_search_summary` log line records the applied mode, the GC pauses and the collection counts during that search.

The repository [global.json](../global.json) pins SDK 11.0.100 with `rollForward: disable` and `allowPrerelease: false`. Local builds, CI and release builds use this SDK.

MSBuildLocator registers MSBuild once per process. At startup it prefers the SDK selected for the startup directory when that version is available among the compatible installed SDKs it discovers. With multiple .NET installations, Locator considers SDKs from the first installation that yields candidates. Workspace health shows the registered MSBuild path. Explicit CLI commands resolve `global.json` for their own working directory through the selected `dotnet` host, including SDK search paths supported by that host. SDK resolution counts against the command timeout. [AR-18](architecture-review/findings.md#ar-18)

Operational compatibility depends on three independently versioned surfaces:

- the MCP client and its support for stdio, JSON Schema, and `tools/list_changed`;
- the MCP C# SDK used by the host;
- Roslyn/MSBuild/.NET SDK compatibility for the target repository.

When runtime behavior differs from the source tree, verify the binary with `get_mcp_server_info`: MCP clients continue using the published process until it is republished and reloaded.
