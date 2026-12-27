namespace RoslynMcpServer.Hosting;

/// <summary>
/// Supplemental help only. Names, types, required/default values, and group membership
/// are generated from the catalog and the registered method schema.
/// </summary>
public static class McpToolHelpCatalog
{
    private const string NavigationListingHelp =
        " An incomplete or stale workspace can hide matches even on empty pages. Check load_workspace diagnostics. "
        + "A complete project graph may still have binding errors. Check get_diagnostics_for_file. "
        + "Set preview=true for up to 400 source characters per location (defaults to RoslynMcp.jsonc preview or false). "
        + "maxResults limits the first page to 1–500 entries (default 50 unless overridden by ROSLYN_MCP_MAX_RESULTS or configuration). "
        + "If results are incomplete, pass only overflowCursor to the same tool for each stored chunk. "
        + "Cursors expire after 30 minutes or earlier on eviction. Narrow the search if the remainder is too large to store.";

    private const string GenericTypeHelp =
        "For solution-wide generic type searches, use IFilter<T> or IFilter`1, optionally namespace-qualified. "
        + "Type parameter identifiers select arity. Spell each containing type's arity for nested types. ";

    private const string ProjectSuggestionHelp =
        "An unmatched project prefix can suggest exact names such as Sample.netcore. Retry with one name or a project path. ";

    private const string FileScopeHelp =
        "Choose directoryPath (one disk directory), directoryPaths (array of disk roots), filePath (one file), "
        + "solutionOnly=true or project (name or project path). The last two select loaded source documents, including linked files. "
        + "Relative directoryPath uses process CWD. Other paths use the workspace directory or CWD without a workspace. "
        + "Overlapping roots and linked documents contribute each normalized file once. "
        + "For markup, configuration and project files use directoryPath instead of solutionOnly or project. "
        + "maxResults is clamped to 1-500. Set maxScanSeconds to 0 to disable the timeout or a positive number of seconds. "
        + ProjectSuggestionHelp;

    private const string ProjectEditHelp =
        " Relative project paths resolve from the loaded workspace directory, or the process working directory when no workspace is loaded. "
        + "After a disk edit, check the workspace cleanup status and call load_workspace before further analysis.";

    private const string LogPageHelp =
        " Filtering precedes the tail. For older text, repeat the same file and filter with logCursor. "
        + "Pages contain up to 65,536 UTF-16 code units plus a continuation notice. Restart after log rotation.";

    private const string TestRouteHelp =
        " A project in the loaded solution inherits SolutionDir and its mapped configuration and platform. "
        + "With binariesPath, pass the directory containing AssemblyName.dll and select a .csproj in the loaded .sln/.slnx. "
        + "The solution build uses MSBuild settings. VSTest runs the DLL directly. "
        + "Omit noBuild and buildPolicy for auto. With binariesPath, noBuild=true requires proof that all build inputs are current.";

    private const string TestEnvironmentHelp =
        " The environment object overrides non-secret strings for this dotnet test only. "
        + "ROSLYN_MCP_ANALYZER_LIFECYCLE accepts \"0\" or \"1\". The server operator can allow other exact variable names "
        + "in ROSLYN_MCP_TEST_ENVIRONMENT_ALLOWLIST (comma-separated). Tests can print their own environment.";

    public static IReadOnlyDictionary<string, McpToolHelpEntry> Entries { get; } = Build();

    public static string BuildServerInstructions(McpToolSurface surface)
    {
        const string search =
            "For C# and .NET use find_symbol_definition for declarations, find_usages for references and search_code for literal text. "
            + "If tools are deferred, search for the exact tool name. "
            + "No workspace? Call load_workspace only for trusted projects and retry. "
            + "Check warnings and overflowCursor for incomplete results.";
        var navigation = surface.RegisteredTools.Any(tool => tool.Group == McpToolGroups.Navigation)
            ? " Use find_symbol_references for positions (filePath+line+column), find_implementations for subtypes and get_call_graph for callers."
            : " For references by position (filePath+line+column), implementations and call graphs, enable the navigation group.";
        var discovery = surface.Profile == McpToolProfileOptions.LiteProfile
            ? " In lite, use list_tool_groups and enable_tool_group for missing tools."
            : string.Empty;
        return search + navigation + discovery;
    }

    public static bool TryGet(string toolName, out McpToolHelpEntry entry)
    {
        foreach (var pair in Entries)
        {
            if (pair.Key.Equals(toolName, StringComparison.Ordinal))
            {
                entry = pair.Value;
                return true;
            }
        }

        entry = null!;
        return false;
    }

    private static IReadOnlyDictionary<string, McpToolHelpEntry> Build() =>
        new Dictionary<string, McpToolHelpEntry>(StringComparer.Ordinal)
        {
            ["list_tool_groups"] = new()
            {
                Workflow = "Use this in lite to find the group for a missing tool. Call enable_tool_group with that group name.",
                RelatedTools = ["get_tool_help", "enable_tool_group"],
            },
            ["get_tool_help"] = new()
            {
                Workflow = "Pass an exact public tool name. Parameters are generated from the live schema, not from this help catalog.",
                Pitfalls = "Unknown names return close matches. This is not a substitute for JSON Schema on tools/list.",
                RelatedTools = ["list_tool_groups", "enable_tool_group"],
            },
            ["enable_tool_group"] = new()
            {
                Workflow = "Pass one exact group name. Adds missing typed tools and sends tools/list_changed. Repeated calls and the full profile are no-ops.",
                Pitfalls = "There is no disable in this release. Clients that ignore tools/list_changed must restart with ROSLYN_MCP_TOOL_GROUPS.",
                RelatedTools = ["list_tool_groups", "get_tool_help"],
            },
            ["get_mcp_server_info"] = new()
            {
                Workflow = "After publishing and reconnecting your MCP client, use this to confirm the process path, server assembly identity, profile, startup groups, dynamic groups, and current tool count. Also shows RoslynMcp.jsonc paths read (exe then cwd), merged keys, unknown-key warnings, parse failures, and whether the solution came from the file or load_workspace. Shows the first recorded cause of stale workspace warnings. "
                    + "Inspect search index prewarm, queued disk changes and TIA baseline capture without starting a load, sync or analysis. "
                    + "A successful capture describes the worker outcome. Individual inputs can still be unknown.",
            },
            ["load_workspace"] = new()
            {
                Prerequisites = "workspacePath must be a .sln, .slnx, or .csproj file. For a solution filter, load the backing .sln or .slnx named in solution.path. A direct .csproj requires require-solution=false in RoslynMcp.jsonc (the default).",
                Workflow = "Call this before C# analysis unless RoslynMcp.jsonc already set workspace-path (first semantic tool loads that path and waits; it does not cancel an in-progress load). [Cache hit] means the previous graph was reused, even with briefOutput or an incomplete load. Check diagnostics before relying on search results. Compares only arguments you passed: omitted configuration/platform/targetFramework/buildArgs do not clear already-loaded values. Passing a different configuration reloads with that configuration and keeps platform/TFM you did not mention. Prefer a solution file for multi-config repos. Pass targetFramework when the project uses TargetFrameworks. run_dotnet_build and run_dotnet_test inherit configuration/platform when omitted. Optional buildArgs is a session suffix for later `dotnet build` (probe and pre-test build). Missing core types in C# metadata references can hide semantic results. Inspect the affected project with get_project_graph and includeCompilationHealth=true. On a large .sln pass briefOutput=true to collapse MSBuild/NuGet warnings; diagnostic lists on failed loads are bounded even with briefOutput=false. logProjectOutputDiagnostics=true logs per-project OutputFilePath/GeneratedFilesOutputDirectory and AnalyzerReference existence/timestamp to the MCP log — use when an analyzer/generator project is not producing generated sources under a Directory.Build.props that overrides OutputPath. shadowCopyInSolutionAnalyzers=true fixes that case: rewrites a provenance-confirmed AnalyzerReference to a shadow copy of the referenced project's own resolved output (requires that project already built once). Activation is session-sticky: cached false/omitted preserves an active overlay; reset_workspace or another load key clears it. Not a RoslynMcp.jsonc key.",
                Pitfalls = "Host abort mid-load is a client timeout, not an MSBuild failure. Restore/design-time warnings do not fail load; NU/MSB/NETSDK errors do. A changed .csproj/.sln does not auto-reopen MSBuild — call again or reset_workspace. Unsaved editor buffers are ignored. logProjectOutputDiagnostics output goes only to the server log (tail_tool_log / read_log_tail), not to this tool's return value. shadowCopyInSolutionAnalyzers requires complete load-session provenance; filename similarity is not evidence, and the tool does not build analyzers itself. Without ROSLYN_MCP_WORKSPACE, cwd is often the user profile so RoslynMcp.jsonc may be read from the wrong place.",
                RelatedTools = ["reset_workspace", "run_dotnet_build", "run_dotnet_test", "get_mcp_server_info"],
            },
            ["reset_workspace"] = new()
            {
                Workflow = "Use after building so the next load_workspace picks up generated obj files and project-graph changes. Also clears a lazy RoslynMcp.jsonc load; the next semantic tool may load again from the file if workspace-path is set.",
                Pitfalls = "Saved .cs edits sync without reset. Do not use this to restart a rebuilt MCP binary — use stop_mcp_server.",
                RelatedTools = ["load_workspace", "stop_mcp_server"],
            },
            ["estimate_affected_tests"] = new()
            {
                Prerequisites = "Requires load_workspace. Retry after source baseline capture completes if the tool reports pending documents. Approximate selection never replaces the full suite or CI.",
                Workflow = "Synchronizes saved disk and MCP edits, then estimates changes since the first load of this solution. depth=changed|direct|di|all (default all) selects a cumulative stage. includeDetails lists changed members, compiled types and classes. run=true builds projects sequentially in the loaded configuration/platform, narrows against the fresh outputs, then tests in parallel without rebuilding. maxParallelProjects=0 uses half the logical processors, with a minimum of one. Use 1 to build and test each project in turn when projects share ports, files or databases. timeoutSeconds applies to each build or test process.",
                Pitfalls = "Unknown snapshots, stale assemblies, observation gaps and unmeasured runtime identities can require the whole project. Empty stages skip the test process. Names in strings or configuration may hide dependencies. Reload of the same solution preserves the baseline and any observation-gap limitation. Failed builds, tests and timeouts leave other projects eligible to run. MCP cancellation kills all active process trees and skips work that has not started.",
                RelatedTools = ["run_test_by_filter", "run_dotnet_test", "load_workspace"],
            },
            ["get_code_skeleton"] = new()
            {
                Workflow = "Pass a .cs file or scan a directory recursively. For directories, set pageSize (1–100, default 20) and pass the next offset to continue. Set includeTests=true to include Test/Tests directories. Directory scans always skip bin/obj.",
                Pitfalls = "Does not accept assemblyName/typeName. Method bodies are stripped.",
                RelatedTools = ["get_class_skeleton", "get_decompiled_class_skeleton"],
            },
            ["get_class_skeleton"] = new()
            {
                Prerequisites = "Requires load_workspace and a document in that workspace.",
                Workflow = "Set includePositions=true to add 1-based line:column comments for declarations. Use these coordinates for an overload in find_symbol_references.",
                RelatedTools = ["get_code_skeleton", "get_decompiled_class_skeleton"],
            },
            ["get_diagnostics_for_file"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                Workflow = "A linked file reports compiler diagnostics per project. Pass project (exact name or project file path) to select one. Pass line (1-based) to check #if symbols and line activity in each selected project. Use the returned id/line/column with get_code_fixes.",
                RelatedTools = ["get_code_fixes", "apply_code_fix"],
            },
            ["find_symbol_definition"] = new()
            {
                Prerequisites = "A new search requires load_workspace.",
                Workflow = "Search source declarations by simple name (case-insensitive) or exact FQN (Namespace.Type or Namespace.Type.Member). "
                    + GenericTypeHelp
                    + "For solution-wide searches, filter by symbolKind (type, method, property, field or event). For interfaces use type. Linked declarations list their projects together. "
                    + "A simple-name miss can suggest up to five source declarations by substring or CamelCase initials. Retry with an exact name. "
                    + "With filePath, use a unique declaration name (case-sensitive) or a position. "
                    + "Pass line and column (1-based), or line and a symbolName matching exactly one identifier on that line. Use project to choose a linked context. "
                    + "Preview shows each declaration line." + NavigationListingHelp,
                Pitfalls = "A name search excludes metadata. A bound position can identify a symbol without source. "
                    + "For references to that symbol use find_symbol_references at the same position. Unsaved buffers are ignored. "
                    + "For external type signatures pass fullTypeName to get_decompiled_class_skeleton.",
                RelatedTools = ["find_usages", "find_symbol_references", "search_code"],
            },
            ["find_usages"] = new()
            {
                Prerequisites = "A new search requires load_workspace.",
                Workflow = "Name-based alias of find_symbol_references. Pass symbolName for a new search. "
                    + "A simple name (case-insensitive) or exact FQN selects source declarations only. All matching groups are listed. "
                    + GenericTypeHelp
                    + "References count once per override chain and source span before paging. Calls bound to distinct overloads stay separate. Preview shows reference lines." + NavigationListingHelp,
                Pitfalls = "An FQN miss never falls back to simple name. For metadata, use find_symbol_references with filePath, line and column at a bound use. "
                    + "Unbound calls may be missing. Check get_diagnostics_for_file and compare search_code. For subtypes use find_implementations.",
                RelatedTools = ["find_symbol_definition", "find_symbol_references", "find_implementations"],
            },
            ["find_symbol_references"] = new()
            {
                Prerequisites = "A new search requires load_workspace.",
                Workflow = "Use filePath, line and column (1-based) at a bound use for metadata references or a specific overload. "
                    + "You can omit column if symbolName matches exactly one identifier on that line. Use project to choose a linked context. "
                    + "Without line, select a unique declaration in the file (case-sensitive). Without filePath, search source declarations by simple name (case-insensitive) or exact FQN. "
                    + GenericTypeHelp
                    + "Name searches count each span once across an override chain. Different overloads and unrelated definitions retain separate rows. "
                    + "With filePath, directOnly=true filters virtual, abstract or override calls to direct receivers. Preview shows reference lines." + NavigationListingHelp,
                Pitfalls = "An FQN miss never falls back to simple name. Overloads on one type share a group. Separate source types with the same FQN have distinct groups. "
                    + "Linked references to the same overload share one row per source span. Unbound calls or attributes can be missing even if their arguments bind. "
                    + "Check get_diagnostics_for_file on the caller and compare search_code.",
                RelatedTools = ["find_usages", "find_symbol_definition"],
            },
            ["find_implementations"] = new()
            {
                Prerequisites = "A new search requires load_workspace.",
                Workflow = "Pass symbolName of a source type for a new search. Find implementing types, derived interfaces and subclasses. "
                    + GenericTypeHelp
                    + "Use transitive=false for direct relationships. Linked declarations list their projects. Short names list a section per base. "
                    + "Copy the qualified name from the section, including type parameters, to select that base. Preview shows the first source location of each related type." + NavigationListingHelp,
                Pitfalls = "A qualified name without type parameters prefers the non-generic declaration or matches an unambiguous generic declaration. "
                    + "A qualified-name miss lists candidates when available. With several bases, maxResults counts section lines as well as result lines.",
                RelatedTools = ["find_usages", "find_symbol_definition"],
            },
            ["get_call_graph"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                Workflow = "className+methodName; overloads need line+column (decl or call site).",
                Pitfalls = "No position + overloads → ambiguity error, not the first. maxNodes still caps lists.",
                RelatedTools = ["find_usages", "get_method_body"],
            },
            ["run_dotnet_build"] = new()
            {
                Prerequisites = "workspacePath must be a .sln, .slnx, .slnf, or .csproj file. A direct .csproj requires require-solution=false in RoslynMcp.jsonc (the default).",
                Workflow = "Build warnings are hidden by default; pass includeBuildWarnings=true to include them. Execution context is shown only on failure, timeout, or an unverified test result. Use after edits to verify compile. Omit configuration/platform to inherit load_workspace. Extra `dotnet build` args inherit from load_workspace `buildArgs`. Default noIncremental=true so up-to-date cache cannot hide errors. Pass projectName with a .sln/.slnx workspacePath to build one project via its solution-folder MSBuild target (`-t`). Configuration on build steps is `-p:Configuration`. Truncated or unparsed output may include reportCursor. Reuse it to fetch retained output without rerunning. Oversized streams keep their start, selected diagnostics, and tail.",
                Pitfalls = "Do not use execute_dotnet_command for ordinary builds. Restore success cannot mask a failed build. timeoutSeconds sets a shared budget for build and restore. Omit for 180 seconds per step and 300 seconds total. 0 disables the server limit. The client's tools/call timeout still applies. projectName requires a full .sln/.slnx. Omit projectName to build a solution filter. Ambiguous names need the virtual path (Folder\\Project).",
                RelatedTools = ["run_dotnet_test", "execute_dotnet_command", "load_workspace"],
            },
            ["run_dotnet_test"] = new()
            {
                Workflow = "Build warnings are hidden by default; pass includeBuildWarnings=true to include them. Execution context is shown only on failure, timeout, or an unverified test result. Runs all tests in the target. Directories are allowed (unlike run_dotnet_build). Omit configuration/platform to inherit load_workspace. Pre-test `dotnet build` also inherits load_workspace `buildArgs`. Failed tests include Standard Output/Error (default 2500/1000 chars, head+tail). Pass includeFullOutput=true or maxOutputChars to raise the cap (safety 100000). Truncated or partial reports may include reportCursor for retained output. Oversized streams keep their start, selected diagnostics, and tail." + TestRouteHelp + TestEnvironmentHelp,
                Pitfalls = "For one class or method use run_specific_test. For a raw VSTest --filter use run_test_by_filter. Do not hand-write filters via execute_dotnet_command. Do not shell-out to capture ConversationId — use includeFullOutput/maxOutputChars.",
                RelatedTools = ["run_specific_test", "run_test_by_filter", "run_dotnet_build", "execute_dotnet_command"],
            },
            ["run_specific_test"] = new()
            {
                Workflow = "Build warnings are hidden by default; pass includeBuildWarnings=true to include them. Execution context is shown only on failure, timeout, or an unverified test result. Provide className and/or methodName. Prefer simple class name plus short method name. The tool builds a VSTest-safe filter internally. Failed-test Standard Output (ConversationId, TestContext) is in the report: default 2500 chars head+tail; includeFullOutput=true or maxOutputChars for more. Truncated or partial reports may include reportCursor for retained output. Oversized streams keep their start, selected diagnostics, and tail." + TestRouteHelp + TestEnvironmentHelp,
                Pitfalls = "Do not use execute_dotnet_command. For TestCategory or a raw FullyQualifiedName expression use run_test_by_filter. At least one of className or methodName is required. Missing StdOut in the report is not a reason to rerun via shell; raise includeFullOutput or maxOutputChars.",
                RelatedTools = ["run_dotnet_test", "run_test_by_filter", "get_test_list", "execute_dotnet_command"],
            },
            ["run_test_by_filter"] = new()
            {
                Workflow = "Build warnings are hidden by default; pass includeBuildWarnings=true to include them. Execution context is shown only on failure, timeout, or an unverified test result. Pass a raw VSTest --filter (FullyQualifiedName~MyClass, TestCategory=Smoke). Without binariesPath, omitting noBuild skips the build only when a configuration is set. Same StdOut/StdErr report knobs as run_specific_test (includeFullOutput, maxOutputChars). Truncated or partial reports may include reportCursor for retained output. Oversized streams keep their start, selected diagnostics, and tail." + TestRouteHelp + TestEnvironmentHelp,
                Pitfalls = "Do not put method () in the filter. Empty filter is an error. Prefer run_specific_test for one class or method.",
                RelatedTools = ["run_specific_test", "run_dotnet_test", "run_dotnet_build", "execute_dotnet_command"],
            },
            ["get_changed_files"] = new()
            {
                Workflow = "Finds the Git checkout containing the supplied file or directory, including linked worktrees and submodules. "
                           + "With no path, uses the first project with a path in the loaded solution, then the process directory. "
                           + "Reports the total and lists the first 80 paths in Git status order. "
                           + "With a loaded solution, suggests projects with 'test' in their names when a source filename stem appears "
                           + "in a changed path or a changed filename stem appears in a source filename stem, ignoring case. "
                           + "Checkout discovery and status share 180s, with up to 3s for cleanup. Use host git diff for patches.",
                Pitfalls = "A client timeout shorter than 180s cancels first. The server limit is the backstop when the client waits longer.",
                RelatedTools = ["run_specific_test"],
            },
            ["get_file_content"] = new()
            {
                Workflow = "Returns disk text with a preview budget of 32,000 UTF-16 code units and 500 lines. "
                           + "LF, CRLF, and CR delimit lines. A final line ending adds no line. "
                           + "If the line limit is exceeded first, the preview contains the first 100 lines. The header shows where to resume a truncated read.",
                Pitfalls = "Use read_file_range for a range of lines or part of a long line.",
                RelatedTools = ["read_file_range", "get_method_body"],
            },
            ["read_file_range"] = new()
            {
                Workflow = "Read numbered disk text without a workspace. Use 1-based startLine and startColumn (UTF-16 on the first line). "
                    + "At most 500 lines and 32,000 UTF-16 units including numbering and notices. "
                    + "For truncation, repeat with the returned startLine, startColumn and lineCount.",
                Pitfalls = "Binary data is rejected. Use UTF-8 or Unicode text with a BOM.",
                RelatedTools = ["get_file_content"],
            },
            ["search_code"] = new()
            {
                Workflow = FileScopeHelp
                    + "Omit all selectors to search workspace roots and linked sources or CWD. Only this default and directoryPath support ripgrep. "
                    + "The managed walk ignores case unless caseSensitive=true. A capped listing (at most 500 lines) gives a lower bound. Set countOnly=true to count matching lines beyond the cap without listing them. "
                    + "Use cs, .cs or *.cs in extension lists, or * alone for all files. "
                    + "Use excludeDirectories for comma-separated, case-insensitive names. Properties skips that name at any depth, ./Properties only directly under each root. The skipped directory count excludes built-in and Git filters. "
                    + "The walk always enters the root and skips bin, obj, .git and .vs below it. Only plain names apply to external linked source ancestors. "
                    + "Set respectGitIgnore=true to run Git in each worktree. Nested rules and negations apply to untracked files. "
                    + "Tracked files still qualify. Git rules apply even inside an explicit root and to linked files.",
                Pitfalls = "Use find_symbol_definition for declarations. Git filtering requires Git on PATH and a worktree for each input. "
                    + "Pass useRipgrep=true to run rg alone, without either managed filter. Ripgrep may skip hidden and gitignored files. "
                    + "Check scanned counts and partial warnings before treating a count as exact or concluding absence.",
                RelatedTools = ["find_symbol_definition", "find_usages"],
            },
            ["list_directory_tree"] = new()
            {
                Workflow = "Tree mode requires directoryPath. Depth 0 shows only the root. Depth 1 includes immediate entries. "
                    + "With filePattern, search names at all depths using * and ? (optional **/ prefix), for example **/appsettings*.json. "
                    + FileScopeHelp
                    + "Both modes skip bin, obj, .git and .vs. Search accepts excludeDirectories as in search_code. "
                    + "Known documents show their projects. Repeat the same query with after set to the last full path for the next page.",
                Pitfalls = "Pages recheck the disk. Restart after changes. File name case follows the platform.",
                RelatedTools = ["search_code", "list_projects"],
            },
            ["get_method_body"] = new()
            {
                Workflow = "Reads disk. If the name is ambiguous, pass declarationLine with the 1-based line of the method identifier.",
                RelatedTools = ["update_method_body", "get_file_content"],
            },
            ["update_file_content"] = new()
            {
                Pitfalls = "Overwrites the entire file and creates missing parent directories. For C# source, charset in .editorconfig takes priority over sourceEncoding in RoslynMcp.jsonc. Existing BOMs are preserved in ordinary source files. Shebang scripts use no BOM and can declare a CodePage.",
                RelatedTools = ["apply_patch", "add_method_to_class"],
            },
            ["apply_patch"] = new()
            {
                Workflow = "The only search-and-replace tool. Default replaceAll=false. Tries exact match, then whitespace-tolerant matching.",
                Pitfalls = "C# patches honor charset in .editorconfig and sourceEncoding in RoslynMcp.jsonc. Without a declaration, a patch preserves the encoding of untouched non-ASCII text. The patch is refused if the replacement cannot be encoded exactly, changes UTF-8 detection for untouched text, or disagrees with a loaded compiler reader. String literals with internal spaces may not match the flexible fallback.",
                RelatedTools = ["update_file_content", "add_using", "update_method_body"],
            },
            ["add_using"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                Workflow = "Prefer this over apply_patch for imports.",
                RelatedTools = ["remove_using", "organize_usings", "apply_patch"],
            },
            ["remove_using"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                RelatedTools = ["add_using", "organize_usings"],
            },
            ["organize_usings"] = new()
            {
                Prerequisites = "Requires load_workspace.",
            },
            ["add_method_to_class"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                Workflow = "Pass a full method declaration. Prefer this over apply_patch.",
                RelatedTools = ["update_method_body", "generate_test_method_stub"],
            },
            ["update_method_body"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                Workflow = "Pass statements or a full block. Use parameterTypes to select a signature, including [] for no parameters.",
                RelatedTools = ["get_method_body", "add_method_to_class"],
            },
            ["add_property_to_class"] = new()
            {
                Prerequisites = "Requires load_workspace.",
            },
            ["add_field_to_class"] = new()
            {
                Prerequisites = "Requires load_workspace.",
            },
            ["remove_member"] = new()
            {
                Prerequisites = "Requires load_workspace.",
            },
            ["add_type_to_class_bases"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                RelatedTools = ["implement_interface"],
            },
            ["implement_interface"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                Workflow = "Adds the interface and NotImplemented stubs for missing members.",
                RelatedTools = ["add_type_to_class_bases", "extract_interface"],
            },
            ["get_code_fixes"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                Workflow = "Call get_diagnostics_for_file first. Use the returned fixIndex with apply_code_fix.",
                RelatedTools = ["get_diagnostics_for_file", "apply_code_fix"],
            },
            ["apply_code_fix"] = new()
            {
                Prerequisites = "Requires load_workspace. Call get_code_fixes first.",
                Pitfalls = "previewOnly=true returns a diff without writing.",
                RelatedTools = ["get_code_fixes"],
            },
            ["extract_interface"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                Pitfalls = "previewOnly=true writes nothing. Default createNewFile=true.",
                RelatedTools = ["implement_interface", "move_type_to_new_file"],
            },
            ["move_type_to_new_file"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                Workflow = "When typeName is omitted, moves every top-level type whose name does not match the current file name.",
                Pitfalls = "previewOnly=true writes nothing.",
            },
            ["run_format"] = new()
            {
                Workflow = "Runs dotnet format. Directories are allowed. verifyOnly checks without writing.",
                RelatedTools = ["execute_dotnet_command"],
            },
            ["rename_symbol"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                Workflow = "Pass line and column together to select an overload. scope=project (default) limits changes to the selected project. "
                    + "Use scope=solution for changes across projects. previewOnly=true (default) shows proposed edits, including the declaration when in scope, without writing.",
                Pitfalls = "Preview is capped at 100 edits and 16,000 characters. With previewOnly=false the server recalculates changes and checks the original file versions on disk before writing. "
                    + "Writes can be partial. Check the report before retrying. To rename a project use rename_project.",
                RelatedTools = ["rename_project", "find_symbol_references"],
            },
            ["generate_test_method_stub"] = new()
            {
                Prerequisites = "Requires load_workspace.",
                RelatedTools = ["add_method_to_class", "run_specific_test"],
            },
            ["explore_assembly"] = new()
            {
                Prerequisites = "load_workspace is required when using assemblyName only.",
                Workflow = "Pass assemblyName without .dll, or assemblyPath to a dll. Lists visible top-level types.",
                RelatedTools = ["decompile_type", "get_decompiled_class_skeleton"],
            },
            ["decompile_type"] = new()
            {
                Prerequisites = "load_workspace is required when using assemblyName only.",
                Workflow = "For large types use get_decompiled_class_skeleton or get_decompiled_method_body instead.",
                RelatedTools = ["explore_assembly", "get_decompiled_class_skeleton", "get_decompiled_method_body", "get_class_skeleton"],
            },
            ["get_decompiled_class_skeleton"] = new()
            {
                Prerequisites = "Load a workspace unless passing assemblyPath.",
                Workflow = "Pass fullTypeName alone to find a BCL or NuGet type in workspace references. "
                    + "If multiple assemblies match, pass project or an explicit assemblyPath. "
                    + "Use project only without assemblyName or assemblyPath. For source use get_class_skeleton.",
                RelatedTools = ["get_class_skeleton", "get_decompiled_method_body", "decompile_type"],
            },
            ["get_decompiled_method_body"] = new()
            {
                Prerequisites = "load_workspace is required when using assemblyName only.",
                Workflow = "Returns all overloads matching methodName.",
                RelatedTools = ["get_decompiled_class_skeleton", "get_method_body"],
            },
            ["list_nuget_packages"] = new()
            {
                Workflow = "Use before adding or upgrading packages. Do not guess installed versions.",
                RelatedTools = ["search_nuget_registry", "list_outdated_packages", "run_nuget_audit"],
            },
            ["run_nuget_audit"] = new()
            {
                Workflow = "Separate from compile errors in run_dotnet_build.",
                RelatedTools = ["list_nuget_packages"],
            },
            ["list_outdated_packages"] = new()
            {
                RelatedTools = ["list_nuget_packages", "search_nuget_registry"],
            },
            ["search_nuget_registry"] = new()
            {
                Workflow = "Verify package id and version before add_package_reference. Do not invent ids or versions.",
                RelatedTools = ["add_package_reference", "list_nuget_packages"],
            },
            ["add_package_reference"] = new()
            {
                Workflow = "Verify id/version with search_nuget_registry first." + ProjectEditHelp,
                RelatedTools = ["search_nuget_registry", "remove_package_reference"],
            },
            ["remove_package_reference"] = new()
            {
                Workflow = "Pass the project file and the package ID." + ProjectEditHelp,
                RelatedTools = ["add_package_reference"],
            },
            ["list_projects"] = new()
            {
                Prerequisites = "Requires a loaded workspace, or pass workspacePath to load one.",
                RelatedTools = ["get_project_graph", "load_workspace"],
            },
            ["get_project_graph"] = new()
            {
                Prerequisites = "Requires a loaded workspace, or pass workspacePath to load one.",
                Workflow = ProjectSuggestionHelp + "Omit project for the graph. Pass an exact project name or project file path for direct dependencies and dependents. Add includeDocuments or includeMetadataReferences for project inputs. Set includeCompilationHealth=true to check compiler errors, warnings, predefined types and references for that project. Continue with the next offset and the same options.",
                RelatedTools = ["list_projects"],
            },
            ["rename_project"] = new()
            {
                Workflow = "Rewrites UTF-8 files and files with a UTF-16 or UTF-32 BOM. XML declarations must match the file encoding. Big-endian UTF-32 XML requires an explicit utf-32BE declaration.",
                Pitfalls = "Default dryRun=true. The preview shows final paths for .csproj, .fsproj, .vbproj, .sln, and .slnx edits. Git checkout roots, occupied destinations, and computed ProjectReference paths in inspected projects are rejected during planning. Use rename_symbol after reload to rename C# symbols.",
                RelatedTools = ["rename_symbol"],
            },
            ["run_dotnet_run"] = new()
            {
                Workflow = "Build warnings are hidden by default; pass includeBuildWarnings=true to include them. Execution context is shown only on failure, timeout, or an unverified test result. Builds first, then runs with --no-build within one timeout; application stdout/stderr are preserved. Runs an executable csproj. Prefer this over execute_dotnet_command or a raw shell. Truncated stdout/stderr may include reportCursor for retained output with the start, selected diagnostics, and tail.",
                RelatedTools = ["execute_dotnet_command", "run_dotnet_build"],
            },
            ["execute_dotnet_command"] = new()
            {
                Workflow = "Raw `dotnet {command}` with truncated stdout/stderr. Prefer specialized build/test/run tools.",
                Pitfalls = "No structured diagnostic parser. Do not use this for ordinary build, test, or filtered tests.",
                RelatedTools = ["run_dotnet_build", "run_dotnet_test", "run_specific_test", "run_test_by_filter", "run_dotnet_run"],
            },
            ["get_test_list"] = new()
            {
                Prerequisites = "Requires load_workspace on the test solution.",
                Workflow = "Optional projectName limits discovery to one loaded Roslyn project (display name, file name, or assembly). Optional nameContains is a case-insensitive substring of the VSTest FQN (namespace, class, method). Both filters run before maxResults.",
                Pitfalls = "Unfiltered count 0 usually means the wrong project was loaded. A filtered count 0 means no match — drop projectName/nameContains before assuming the wrong .sln. Unknown or ambiguous projectName returns the project list, not an empty JSON. Project match is exact, not Contains.",
                RelatedTools = ["run_specific_test", "run_test_by_filter", "list_projects"],
            },
            ["read_log_tail"] = new()
            {
                Workflow = "Omit filePath to read the latest MCP server log. Same default as tail_tool_log." + LogPageHelp,
                RelatedTools = ["tail_tool_log"],
            },
            ["tail_tool_log"] = new()
            {
                Workflow = "Shortcut for the latest logs/mcp-*.log file." + LogPageHelp,
                RelatedTools = ["read_log_tail"],
            },
            ["manage_agent_scratchpad"] = new()
            {
                Workflow = "Actions: read, write, append, clear. File lives at .agent_memory/scratchpad.md under process CWD.",
                Pitfalls = "Writes files. CWD may be the repo root or the user profile depending on how the server was started.",
            },
            ["stop_mcp_server"] = new()
            {
                Workflow = "Stops this process after the tool returns so a rebuilt binary can be reloaded.",
                Pitfalls = "Do not use this to refresh saved .cs — they sync automatically. For obj/.csproj graph: reset_workspace then load_workspace.",
                RelatedTools = ["reset_workspace"],
            },
        };
}
