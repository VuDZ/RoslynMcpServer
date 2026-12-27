using System.ComponentModel;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Services;

namespace RoslynMcpServer.Tools;

public sealed class NavigationTools
{
    public NavigationTools(
        SolutionManager solutionManager,
        ILogger<NavigationTools> logger,
        TimeProvider? timeProvider = null)
    {
        _solutionManager = solutionManager;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    [McpServerTool(Name = "find_symbol_references", Title = "Find symbol references")]
    [Description(
        "Find C# references in the loaded workspace. For metadata or an overload, pass filePath+line+column at a bound use. "
        + "Name/FQN selects source declarations only. Unbound calls may be missing. Check get_diagnostics_for_file.")]
    public async Task<string> FindSymbolReferences(
        [Description("Simple name (case-sensitive in a file) or exact FQN. Optional with filePath+line+column.")]
        string? symbolName = null,
        [Description("C# file for a position or unique declaration. Omit for solution-wide search.")]
        string? filePath = null,
        [Description("1-based. Requires filePath and column or symbolName.")]
        int? line = null,
        [Description("1-based. Omit only if symbolName matches exactly one identifier on the line.")]
        int? column = null,
        [Description("Listing cap 1–500. Default 50 / ROSLYN_MCP_MAX_RESULTS / RoslynMcp.jsonc max-results; explicit wins.")]
        int? maxResults = null,
        [Description("True: append source line (max 400 chars). Omit → RoslynMcp.jsonc preview, else false.")]
        bool? preview = null,
        [Description("Pass alone for the next stored chunk.")]
        string? overflowCursor = null,
        [Description("Requires filePath. Keep direct receivers of class virtual/override/abstract methods. Cross-project types match by FQN.")]
        bool directOnly = false,
        [Description("With filePath: exact project name or project file path.")]
        string? project = null,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(FindSymbolReferences);

        try
        {
            if (!string.IsNullOrWhiteSpace(overflowCursor))
            {
                var chunk = NavigationOverflowStore.TryTakeChunk(overflowCursor);
                return ToolTelemetry.TraceAndReturn(
                    toolName,
                    NavigationListingHelper.FormatOverflowChunkResponse(chunk),
                    success: chunk.Ok);
            }

            if (ValidateNameOrPosition(symbolName, filePath, line, column, project) is { } selectionError)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, selectionError);
            }

            var trimmedName = symbolName?.Trim() ?? string.Empty;
            var resolvedMax = NavigationListingHelper.ResolveMaxResults(
                maxResults,
                _solutionManager.FileSettings.MaxResults);
            var resolvedPreview = NavigationListingHelper.ResolvePreview(
                preview,
                _solutionManager.FileSettings.Preview);
            var hasFilePath = !string.IsNullOrWhiteSpace(filePath);

            var directOnlyGuard = VirtualReferenceClassifier.ValidateDirectOnlyRequiresFilePath(directOnly, hasFilePath);
            if (directOnlyGuard is not null)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, directOnlyGuard);
            }

            if (line is not null && !hasFilePath)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    "Error: `line` requires `filePath`. Pass the .cs file containing that line, or omit both for name/FQN search.");
            }

            if (!hasFilePath)
            {
                return await FindReferencesByNameAsync(
                        toolName,
                        trimmedName,
                        resolvedPreview,
                        resolvedMax,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath!);
            var document = await _solutionManager.FindDocumentAsync(fullPath, cancellationToken);
            if (document is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, FormatMissingDocument(fullPath));
            }

            var solution = await _solutionManager.GetSanitizedPublishedSolutionAsync(cancellationToken).ConfigureAwait(false)
                ?? document.Project.Solution;
            var (selection, error) = await FileSymbolSelection.ResolveAsync(
                solution.GetDocument(document.Id) ?? document,
                _solutionManager.GetLoadedWorkspacePath(),
                project,
                trimmedName,
                line,
                column,
                cancellationToken).ConfigureAwait(false);
            if (selection is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, _solutionManager.WithSearchCoverage(solution, error!));
            }

            if (trimmedName.Length == 0)
            {
                trimmedName = selection.Symbol.Name;
            }

            ISymbol? requestedSymbol = null;
            var (references, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                async sol =>
                {
                    ISymbol mappedSymbol;
                    if (selection.AbsolutePosition is int absolutePosition)
                    {
                        mappedSymbol = await RemapSymbolAtPositionAsync(
                            sol,
                            selection.Document.Id,
                            absolutePosition,
                            trimmedName,
                            cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        mappedSymbol = await RemapDeclaredSymbolAsync(
                            sol,
                            selection.Document.Id,
                            trimmedName,
                            (root, model, ct) =>
                            {
                                var matches = FileDeclarationCollector.Collect(root, model, trimmedName, ct);
                                return matches.Count == 1 ? matches[0].Symbol : null;
                            },
                            cancellationToken).ConfigureAwait(false);
                    }

                    requestedSymbol = mappedSymbol;
                    return await SymbolFinder.FindReferencesAsync(mappedSymbol, sol, cancellationToken)
                        .ConfigureAwait(false);
                },
                () => _solutionManager.GetSanitizedPublishedSolution(),
                solution,
                cancellationToken).ConfigureAwait(false);
            var locations = GetBoundSourceReferences(references)
                .DistinctBy(location => (location.Document.Id, location.Location.SourceSpan))
                .ToList();

            if (locations.Count == 0)
            {
                return ToolTelemetry.TraceAndReturn(
                    toolName,
                    _solutionManager.WithSearchCoverage(
                        solution,
                        $"No usages found for `{trimmedName}`.{selection.ProjectNote}{Environment.NewLine}{CoverageNote([selection.Symbol], noUsages: true)}"));
            }

            if (requestedSymbol is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    $"Unable to resolve symbol `{trimmedName}` for reference classification.");
            }

            var filter = await VirtualReferenceClassifier
                .ApplyAsync(requestedSymbol, locations, directOnly, cancellationToken)
                .ConfigureAwait(false);
            if (filter.Error is not null)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, filter.Error);
            }

            var sites = ReferenceSite.Collect(filter.Locations);
            var textByDocument = resolvedPreview ? new Dictionary<DocumentId, SourceText>() : null;
            var lines = new List<string>(sites.Count);
            foreach (var site in sites)
            {
                var location = await FormatReferenceSiteAsync(site, textByDocument, cancellationToken).ConfigureAwait(false);
                lines.Add("- " + location);
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Found {sites.Count} usages for '{trimmedName}':{selection.ProjectNote}");
            if (filter.Note is not null)
            {
                sb.AppendLine();
                sb.AppendLine(filter.Note);
            }

            if (CoverageNote([requestedSymbol], noUsages: false) is { } note)
            {
                sb.AppendLine(note);
            }

            sb.AppendLine();
            NavigationListingHelper.AppendCappedLines(
                sb,
                lines,
                resolvedMax,
                "location(s)",
                _solutionManager.GetSearchCoverageWarning(solution));

            return ToolTelemetry.TraceAndReturn(toolName, sb.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to find references for {SymbolName} in {FilePath}", symbolName, filePath);
            return ToolTelemetry.TraceFailureAndReturn(
                toolName,
                WorkspaceLoadGuidance.FormatCaughtException(
                    ex,
                    $"Failed to find references for `{symbolName}`: {ex.Message}",
                    filePath));
        }
    }

    [McpServerTool(Name = "find_symbol_definition", Title = "Find symbol definitions in workspace")]
    [Description(
        "Find C# source declarations by name, FQN or position. "
        + "For suggestions, try part of a name or CamelCase initials (at least 3 characters). "
        + "Positions support metadata. Linked declarations list projects.")]
    public async Task<string> FindSymbolDefinition(
        [Description("Simple name (case-sensitive in a file) or exact FQN. Optional with filePath+line+column.")]
        string? symbolName = null,
        [Description("C# file for a position or unique declaration. Omit for solution-wide search.")]
        string? filePath = null,
        [Description("1-based. Requires filePath and column or symbolName.")]
        int? line = null,
        [Description("1-based. Omit only if symbolName matches exactly one identifier on the line.")]
        int? column = null,
        [Description("Cap 1–500. Default 50 / ROSLYN_MCP_MAX_RESULTS / RoslynMcp.jsonc max-results; explicit wins.")]
        int? maxResults = null,
        [Description("True: append source line (max 400 chars). Omit → RoslynMcp.jsonc preview, else false.")]
        bool? preview = null,
        [Description("Pass alone for the next stored chunk.")]
        string? overflowCursor = null,
        [Description("Solution-wide only: type, method, property, field or event.")] string? symbolKind = null,
        [Description("With filePath: exact project name or project file path.")]
        string? project = null,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(FindSymbolDefinition);

        try
        {
            if (!string.IsNullOrWhiteSpace(overflowCursor))
            {
                var chunk = NavigationOverflowStore.TryTakeChunk(overflowCursor);
                return ToolTelemetry.TraceAndReturn(
                    toolName,
                    NavigationListingHelper.FormatOverflowChunkResponse(chunk),
                    success: chunk.Ok);
            }

            if (ValidateNameOrPosition(symbolName, filePath, line, column, project) is { } selectionError)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, selectionError);
            }

            var trimmedName = symbolName?.Trim() ?? string.Empty;
            var resolvedMax = NavigationListingHelper.ResolveMaxResults(
                maxResults,
                _solutionManager.FileSettings.MaxResults);
            var resolvedPreview = NavigationListingHelper.ResolvePreview(preview, _solutionManager.FileSettings.Preview);
            var hasFilePath = !string.IsNullOrWhiteSpace(filePath);

            SymbolKind? requestedKind = symbolKind?.Trim().ToLowerInvariant() switch
            {
                "type" => SymbolKind.NamedType,
                "method" => SymbolKind.Method,
                "property" => SymbolKind.Property,
                "field" => SymbolKind.Field,
                "event" => SymbolKind.Event,
                _ => null,
            };
            if (symbolKind is not null && requestedKind is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    $"Error: `symbolKind` value `{symbolKind}` is unsupported. Use type, method, property, field or event. "
                    + "For interfaces use `symbolKind=type`.");
            }

            if (requestedKind is not null && hasFilePath)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    "Error: `symbolKind` requires a solution-wide name without `filePath`. Use type, method, property, field or event.");
            }

            if (line is not null && !hasFilePath)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(FindSymbolDefinition),
                    "Error: `line` requires `filePath`. Pass the .cs file containing that line.");
            }

            var solution = await _solutionManager.GetSanitizedPublishedSolutionAsync(cancellationToken).ConfigureAwait(false);
            if (solution is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(FindSymbolDefinition),
                    _solutionManager.FormatNoPublishedSolutionMessage(
                        "Error: No active workspace."));
            }

            List<ISymbol> symbols;
            var projectNote = string.Empty;
            if (hasFilePath)
            {
                var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath!);
                var document = await _solutionManager.FindDocumentAsync(fullPath, cancellationToken).ConfigureAwait(false);
                if (document is null)
                {
                    return ToolTelemetry.TraceFailureAndReturn(
                        nameof(FindSymbolDefinition),
                        _solutionManager.WithSearchCoverage(solution, $"Could not resolve Roslyn document for file: `{fullPath}`."));
                }

                var (selection, error) = await FileSymbolSelection.ResolveAsync(
                    solution.GetDocument(document.Id) ?? document,
                    _solutionManager.GetLoadedWorkspacePath(),
                    project,
                    trimmedName,
                    line,
                    column,
                    cancellationToken).ConfigureAwait(false);
                if (selection is null)
                {
                    return ToolTelemetry.TraceFailureAndReturn(toolName, _solutionManager.WithSearchCoverage(solution, error!));
                }

                projectNote = selection.ProjectNote;
                if (selection.AbsolutePosition is int absolutePosition)
                {
                    var (definitionSymbol, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                        async sol =>
                        {
                            var mapped = await RemapSymbolAtPositionAsync(
                                sol,
                                selection.Document.Id,
                                absolutePosition,
                                trimmedName,
                                cancellationToken).ConfigureAwait(false);
                            var sourceDef = await SymbolFinder.FindSourceDefinitionAsync(mapped, sol, cancellationToken)
                                .ConfigureAwait(false);
                            return sourceDef ?? mapped;
                        },
                        () => _solutionManager.GetSanitizedPublishedSolution(),
                        solution,
                        cancellationToken).ConfigureAwait(false);

                    symbols = [definitionSymbol];
                    if (trimmedName.Length == 0)
                    {
                        trimmedName = definitionSymbol.Name;
                    }
                }
                else
                {
                    symbols = [selection.Symbol];
                }
            }
            else
            {
                var (declarations, resolveError) = await ResolveDeclarationsOnSanitizedAsync(
                    solution,
                    trimmedName,
                    SymbolFilter.Type | SymbolFilter.Member,
                    cancellationToken).ConfigureAwait(false);

                if (resolveError is not null)
                {
                    var normalized = SymbolDeclarationResolver.NormalizeFqn(trimmedName);
                    if (normalized.Contains('.') && !normalized.EndsWith('.'))
                    {
                        resolveError += Environment.NewLine
                            + "For an external type, try `get_decompiled_class_skeleton` with `fullTypeName`. "
                            + "In lite, use `enable_tool_group` with group `decompile` first.";
                    }

                    return ToolTelemetry.TraceFailureAndReturn(
                        nameof(FindSymbolDefinition),
                        _solutionManager.WithSearchCoverage(solution, resolveError));
                }

                symbols = declarations.Where(s => requestedKind is null || s.Kind == requestedKind).ToList();
                if (symbols.Count == 0)
                {
                    var kind = symbolKind?.Trim() ?? "type or member";
                    var (suggestions, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                        async sol =>
                        {
                            var groups = await DefinitionSuggestions.FindAsync(
                                sol,
                                trimmedName,
                                requestedKind,
                                resolvedMax,
                                cancellationToken).ConfigureAwait(false);
                            return DefinitionLocationFormatter.FormatSuggestions(sol, groups);
                        },
                        () => _solutionManager.GetSanitizedPublishedSolution(),
                        solution,
                        cancellationToken).ConfigureAwait(false);
                    var retryHint = suggestions.Length == 0 && DefinitionSuggestions.IsSimpleName(trimmedName)
                        ? "Retry with a distinctive part of the name (at least 3 characters)." + Environment.NewLine
                        : string.Empty;
                    return ToolTelemetry.TraceAndReturn(
                        nameof(FindSymbolDefinition),
                        _solutionManager.WithSearchCoverage(
                            solution,
                            $"Symbol `{trimmedName}` was not found in the current solution (no matching {kind} declarations)."
                            + Environment.NewLine + retryHint + SymbolDeclarationResolver.NameSearchGuidance + suggestions));
                }
            }

            var locationLines = new List<string>();
            var textByDocument = resolvedPreview ? new Dictionary<DocumentId, SourceText>() : null;
            foreach (var (symbol, location, projects) in DefinitionLocationFormatter.GroupLocations(solution, symbols))
            {
                if (location is null)
                {
                    locationLines.Add(DefinitionLocationFormatter.FormatNoSourceLocations(symbol) + "\n");
                    continue;
                }

                string? previewLine = null;
                if (textByDocument is not null)
                {
                    previewLine = await GetSourceLineAtAsync(solution, location, textByDocument, cancellationToken)
                        .ConfigureAwait(false);
                    if (string.IsNullOrEmpty(previewLine))
                    {
                        previewLine = "(source line unavailable)";
                    }
                }

                locationLines.Add(DefinitionLocationFormatter.FormatLocation(symbol, location, previewLine, projects) + "\n");
            }

            var sb = new StringBuilder();
            var entryLabel = locationLines.Count == 1 ? "entry" : "entries";
            sb.AppendLine($"Found {locationLines.Count} declaration {entryLabel} matching `{trimmedName}` ({symbols.Count} Roslyn symbol(s)).{projectNote}");
            if (!hasFilePath && requestedKind is null && symbols.Any(symbol => symbol.Kind != symbols[0].Kind))
            {
                sb.AppendLine("Use `symbolKind` to narrow the results to type, method, property, field or event.");
            }
            sb.AppendLine();
            NavigationListingHelper.AppendCappedLines(
                sb,
                locationLines,
                resolvedMax,
                "location(s)",
                _solutionManager.GetSearchCoverageWarning(solution));

            return ToolTelemetry.TraceAndReturn(toolName, sb.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to find definition locations for {SymbolName}", symbolName);
            return ToolTelemetry.TraceFailureAndReturn(
                toolName,
                WorkspaceLoadGuidance.FormatCaughtException(
                    ex,
                    $"Failed to find definitions for `{symbolName}`: {ex.Message}"));
        }
    }

    [McpServerTool(Name = "find_usages", Title = "Find symbol usages across solution")]
    [Description(
        "Find uses of C# source declarations in the loaded workspace. Unbound calls may be missing. "
        + "For metadata use find_symbol_references by position.")]
    public async Task<string> FindUsages(
        [Description("Simple name (case-insensitive) or exact FQN (Namespace.Type.Member). Required unless continuing.")]
        string? symbolName = null,
        [Description("Listing cap 1–500. Default 50 / ROSLYN_MCP_MAX_RESULTS / RoslynMcp.jsonc max-results; explicit wins.")]
        int? maxResults = null,
        [Description("True: append source line (max 400 chars). Omit → RoslynMcp.jsonc preview, else false.")]
        bool? preview = null,
        [Description("Pass alone for the next stored chunk.")]
        string? overflowCursor = null,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(FindUsages);

        try
        {
            if (!string.IsNullOrWhiteSpace(overflowCursor))
            {
                var chunk = NavigationOverflowStore.TryTakeChunk(overflowCursor);
                return ToolTelemetry.TraceAndReturn(
                    toolName,
                    NavigationListingHelper.FormatOverflowChunkResponse(chunk),
                    success: chunk.Ok);
            }

            if (string.IsNullOrWhiteSpace(symbolName))
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, "Error: provide `symbolName` for a new search or `overflowCursor` to continue.");
            }

            return await FindReferencesByNameAsync(
                    toolName,
                    symbolName.Trim(),
                    NavigationListingHelper.ResolvePreview(preview, _solutionManager.FileSettings.Preview),
                    NavigationListingHelper.ResolveMaxResults(maxResults, _solutionManager.FileSettings.MaxResults),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(toolName, "`find_usages` was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FindUsages failed for {SymbolName}", symbolName);
            return ToolTelemetry.TraceFailureAndReturn(
                toolName,
                WorkspaceLoadGuidance.FormatCaughtException(
                    ex,
                    $"Failed to find usages for `{symbolName}`: {ex.Message}"));
        }
    }

    [McpServerTool(Name = "find_implementations", Title = "Find interface implementations or derived types")]
    [Description(
        "Find implementations, derived interfaces and subclasses of a C# source type in the loaded workspace. "
        + "Short names return one section per base.")]
    public async Task<string> FindImplementations(
        [Description("Simple name or exact qualified name (Demo.IProvider<T>). Required unless continuing.")]
        string? symbolName = null,
        [Description("When true (default), include indirect implementations and derived types.")]
        bool transitive = true,
        [Description("Listing cap 1–500. Default 50 / ROSLYN_MCP_MAX_RESULTS / RoslynMcp.jsonc max-results; explicit wins.")]
        int? maxResults = null,
        [Description("True: append source line (max 400 chars). Omit → RoslynMcp.jsonc preview, else false.")]
        bool? preview = null,
        [Description("Pass alone for the next stored chunk.")]
        string? overflowCursor = null,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(FindImplementations);

        try
        {
            if (!string.IsNullOrWhiteSpace(overflowCursor))
            {
                var chunk = NavigationOverflowStore.TryTakeChunk(overflowCursor);
                return ToolTelemetry.TraceAndReturn(
                    toolName,
                    NavigationListingHelper.FormatOverflowChunkResponse(chunk),
                    success: chunk.Ok);
            }

            if (string.IsNullOrWhiteSpace(symbolName))
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, "Error: provide `symbolName` for a new search or `overflowCursor` to continue.");
            }

            var resolvedMax = NavigationListingHelper.ResolveMaxResults(
                maxResults,
                _solutionManager.FileSettings.MaxResults);
            var resolvedPreview = NavigationListingHelper.ResolvePreview(
                preview,
                _solutionManager.FileSettings.Preview);
            var solution = await _solutionManager.GetSanitizedPublishedSolutionAsync(cancellationToken).ConfigureAwait(false);
            if (solution is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    _solutionManager.FormatNoPublishedSolutionMessage(
                        "Error: No active workspace."));
            }

            var trimmedName = symbolName.Trim();
            var ((declarations, resolveError), _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                sol => SymbolDeclarationResolver.ResolveImplementationBasesAsync(
                    sol, trimmedName, _logger, _timeProvider, cancellationToken),
                () => _solutionManager.GetSanitizedPublishedSolution(),
                solution,
                cancellationToken).ConfigureAwait(false);

            if (resolveError is not null)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    _solutionManager.WithSearchCoverage(solution, resolveError));
            }

            var typeSymbols = declarations
                .OfType<INamedTypeSymbol>()
                .Distinct(SymbolEqualityComparer.Default)
                .Cast<INamedTypeSymbol>()
                .OrderBy(SymbolDeclarationResolver.GetImplementationBaseFqn, StringComparer.Ordinal)
                .ToList();

            if (typeSymbols.Count == 0)
            {
                return ToolTelemetry.TraceAndReturn(
                    toolName,
                    _solutionManager.WithSearchCoverage(
                        solution,
                        $"No type declaration named `{trimmedName}` was found in the current solution."
                        + Environment.NewLine + SymbolDeclarationResolver.NameSearchGuidance));
            }

            var unsupported = typeSymbols
                .Where(t => t.TypeKind is not (TypeKind.Interface or TypeKind.Class or TypeKind.Struct))
                .ToList();
            var supported = typeSymbols
                .Where(t => t.TypeKind is TypeKind.Interface or TypeKind.Class or TypeKind.Struct)
                .ToList();

            if (supported.Count == 0)
            {
                var first = unsupported[0];
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    $"Symbol `{trimmedName}` is a {first.TypeKind}; only interfaces, classes, and structs are supported.");
            }

            // Declaring locations on the resolve snapshot; remap before SymbolFinder on any retry snapshot.
            var baseDeclLocations = supported
                .Select(type => GetRequiredDeclaringLocation(type, solution, trimmedName))
                .ToList();

            var ((searchSolution, results), _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                async sol =>
                {
                    // Search every compilation before grouping linked types. Each project can add its own descendants.
                    var matches = new List<(INamedTypeSymbol Base, IEnumerable<INamedTypeSymbol> Related)>();
                    foreach (var baseDecl in baseDeclLocations)
                    {
                        var mappedType = await RemapDeclaredSymbolAtSpanAsync<INamedTypeSymbol>(
                            sol,
                            baseDecl.DocumentId,
                            baseDecl.Span,
                            trimmedName,
                            cancellationToken).ConfigureAwait(false);
                        var related = await FindRelatedTypesAsync(mappedType, sol, transitive, cancellationToken)
                            .ConfigureAwait(false);
                        matches.Add((mappedType, related));
                    }

                    return (sol, matches);
                },
                () => _solutionManager.GetSanitizedPublishedSolution(),
                solution,
                cancellationToken).ConfigureAwait(false);

            var listing = await ImplementationListingFormatter.FormatAsync(
                searchSolution,
                trimmedName,
                results,
                transitive,
                resolvedMax,
                resolvedPreview,
                _solutionManager.GetSearchCoverageWarning(searchSolution),
                cancellationToken).ConfigureAwait(false);
            return ToolTelemetry.TraceAndReturn(toolName, listing);
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(toolName, "`find_implementations` was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FindImplementations failed for {SymbolName}", symbolName);
            return ToolTelemetry.TraceFailureAndReturn(
                toolName,
                WorkspaceLoadGuidance.FormatCaughtException(
                    ex,
                    $"Failed to find implementations for `{symbolName}`: {ex.Message}"));
        }
    }

    internal static async Task<IEnumerable<INamedTypeSymbol>> FindRelatedTypesAsync(
        INamedTypeSymbol type,
        Solution solution,
        bool transitive,
        CancellationToken cancellationToken)
    {
        if (type.TypeKind != TypeKind.Interface)
        {
            return await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive, projects: null, cancellationToken)
                .ConfigureAwait(false);
        }

        // Roslyn reports implementing classes and structs separately from interface inheritance.
        var implementations = await SymbolFinder.FindImplementationsAsync(
            type,
            solution,
            transitive,
            projects: null,
            cancellationToken).ConfigureAwait(false);
        var interfaces = await SymbolFinder.FindDerivedInterfacesAsync(
            type,
            solution,
            transitive,
            projects: null,
            cancellationToken).ConfigureAwait(false);
        return interfaces.Concat(implementations);
    }

    private static string? ValidateNameOrPosition(string? symbolName, string? filePath, int? line, int? column, string? project)
    {
        if (project is not null && string.IsNullOrWhiteSpace(filePath))
        {
            return "Error: `project` requires `filePath`. Pass the .cs file to search in this project.";
        }

        if (!string.IsNullOrWhiteSpace(symbolName))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(filePath) || line is null)
        {
            return "Error: provide `symbolName`, or `filePath` with both `line` and `column`.";
        }

        return column is null
            ? "Error: with `filePath` and `line`, provide `symbolName` to match exactly one identifier on that line or pass `column` (1-based)."
            : null;
    }

    private const string ReferenceCoverageNote =
        "Semantic references may be incomplete if Roslyn cannot bind extension methods or receiver types (including C++/CLI). "
        + "Check the caller with `get_diagnostics_for_file` for missing references (e.g. CS0518) "
        + "and use `search_code` to locate possible calls.";

    private static string? CoverageNote(IReadOnlyList<ISymbol> symbols, bool noUsages)
    {
        if (symbols.Any(IsAttribute))
        {
            // SymbolFinder may return no candidate for a missing attribute base even when arguments bind.
            return "Roslyn can omit attribute applications when the caller cannot resolve System.Attribute, "
                + "even if the arguments bind. Check the attribute name with `get_diagnostics_for_file` "
                + "(CS0012, CS0518) and use `search_code` to locate possible applications.";
        }

        return noUsages || symbols.Any(symbol => symbol is IMethodSymbol) ? ReferenceCoverageNote : null;
    }

    private static bool IsAttribute(ISymbol symbol)
    {
        var type = symbol is IMethodSymbol { MethodKind: MethodKind.Constructor }
            ? symbol.ContainingType
            : symbol as INamedTypeSymbol;
        for (var current = type?.BaseType; current is not null; current = current.BaseType)
        {
            if (current.Name == nameof(Attribute) && current.ToDisplayString() == "System.Attribute")
            {
                return true;
            }
        }

        return false;
    }

    private async Task<string> FindReferencesByNameAsync(
        string toolName,
        string trimmedName,
        bool preview,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var solution = await _solutionManager.GetSanitizedPublishedSolutionAsync(cancellationToken).ConfigureAwait(false);
        if (solution is null)
        {
            return ToolTelemetry.TraceFailureAndReturn(
                toolName,
                _solutionManager.FormatNoPublishedSolutionMessage(
                    "Error: No active workspace."));
        }

        var (symbols, resolveError) = await ResolveDeclarationsOnSanitizedAsync(
            solution,
            trimmedName,
            SymbolFilter.Type | SymbolFilter.Member,
            cancellationToken).ConfigureAwait(false);

        if (resolveError is not null)
        {
            return ToolTelemetry.TraceFailureAndReturn(toolName, _solutionManager.WithSearchCoverage(solution, resolveError));
        }

        if (symbols.Count == 0)
        {
            return ToolTelemetry.TraceAndReturn(
                toolName,
                _solutionManager.WithSearchCoverage(
                    solution,
                    $"No declarations named `{trimmedName}` were found in the current solution."
                    + Environment.NewLine + SymbolDeclarationResolver.NameSearchGuidance
                    + Environment.NewLine + ReferenceCoverageNote));
        }

        // Capture declaring locations on the resolve snapshot; remap before SymbolFinder on any retry snapshot.
        var groups = ReferenceDeclarationGroup.Create(solution, symbols, cancellationToken);
        var groupDeclLocations = groups
            .Select(group => (
                group.Label,
                group.Symbols,
                DeclaringLocations: group.Symbols.Select(s => GetRequiredDeclaringLocation(s, solution, trimmedName)).ToList()))
            .ToList();

        var (groupResults, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                async sol =>
                {
                    var owners = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
                    for (var index = 0; index < groupDeclLocations.Count; index++)
                    {
                        foreach (var declaringLocation in groupDeclLocations[index].DeclaringLocations)
                        {
                            var mappedSymbol = await RemapDeclaredSymbolAtSpanAsync<ISymbol>(
                                sol,
                                declaringLocation.DocumentId,
                                declaringLocation.Span,
                                trimmedName,
                                cancellationToken).ConfigureAwait(false);
                            owners.TryAdd(mappedSymbol.OriginalDefinition, index);
                        }
                    }

                    var sites = await FindReferenceSitesAsync(sol, owners, groupDeclLocations.Count, cancellationToken)
                        .ConfigureAwait(false);
                    return groupDeclLocations.Select((group, index) => (
                        group.Label,
                        group.Symbols,
                        Locations: sites[index])).ToList();
                },
                () => _solutionManager.GetSanitizedPublishedSolution(),
                solution,
                cancellationToken)
            .ConfigureAwait(false);

        var totalLocations = groupResults.Sum(g => g.Locations.Count);
        var sb = new StringBuilder();
        sb.AppendLine($"## References for `{trimmedName}`");
        sb.AppendLine();
        sb.AppendLine($"Found **{groupResults.Count}** declaration group(s), **{totalLocations}** location(s).");
        sb.AppendLine();

        foreach (var (label, groupSymbols, locations) in groupResults)
        {
            var kindLabel = groupSymbols[0] switch
            {
                INamedTypeSymbol t => GetTypeKindLabel(t),
                IMethodSymbol => "method",
                IPropertySymbol => "property",
                IEventSymbol => "event",
                IFieldSymbol => "field",
                _ => groupSymbols[0].Kind.ToString().ToLowerInvariant()
            };

            var overloadCount = CountMethodOverloads(groupSymbols);
            sb.AppendLine(
                $"- {label} ({kindLabel}"
                + (overloadCount > 1 ? $", {overloadCount} overloads" : string.Empty)
                + $", {locations.Count} location(s))");
        }

        sb.AppendLine();

        if (CoverageNote(symbols, totalLocations == 0) is { } note)
        {
            sb.AppendLine(note);
            sb.AppendLine();
        }

        if (totalLocations == 0)
        {
            sb.AppendLine("No in-source references were returned.");
            return ToolTelemetry.TraceAndReturn(toolName, _solutionManager.WithSearchCoverage(solution, sb.ToString().TrimEnd()));
        }

        var textByDocument = preview ? new Dictionary<DocumentId, SourceText>() : null;
        var lines = new List<string>(totalLocations);

        foreach (var (label, _, locations) in groupResults)
        {
            foreach (var site in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var location = await FormatReferenceSiteAsync(site, textByDocument, cancellationToken).ConfigureAwait(false);
                lines.Add($"- {label} {location}");
            }
        }

        NavigationListingHelper.AppendCappedLines(
            sb,
            lines,
            maxResults,
            "location(s)",
            _solutionManager.GetSearchCoverageWarning(solution));

        return ToolTelemetry.TraceAndReturn(toolName, sb.ToString().TrimEnd());
    }

    private static async Task<List<ReferenceSite>[]> FindReferenceSitesAsync(
        Solution solution,
        Dictionary<ISymbol, int> owners,
        int groupCount,
        CancellationToken cancellationToken)
    {
        var locations = Enumerable.Range(0, groupCount)
            .Select(_ => new Dictionary<ReferenceLocation, (int Group, string? Overload)>())
            .ToArray();
        // Roslyn cascades every override search to related declarations. Keep references via
        // unselected bases for an FQN, but run searches only for the requested declarations.
        foreach (var (symbol, group) in owners.ToArray())
        {
            var references = await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken).ConfigureAwait(false);
            foreach (var reference in references)
            {
                var definition = reference.Definition.OriginalDefinition;
                owners.TryAdd(definition, group);
                var owner = owners[definition];
                var root = OverrideRoot(definition);
                var family = owners.GetValueOrDefault(root, owner);
                var signature = root is IMethodSymbol ? MethodSignature(root) : null;
                foreach (var location in GetBoundSourceReferences([reference]))
                {
                    // A bound call selects an overload. nameof can refer to the whole method group.
                    var overload = location.CandidateReason == CandidateReason.MemberGroup ? null : signature;
                    locations[family].TryAdd(location, (owner, overload));
                }
            }
        }

        // A linked span may bind to the base and its override, or to unrelated methods.
        // Merge projects within the override chain only, retaining the bound declaration for the row.
        var results = Enumerable.Range(0, groupCount).Select(_ => new List<ReferenceSite>()).ToArray();
        foreach (var family in locations)
        {
            foreach (var site in ReferenceSite.Collect(family.Keys, location => family[location].Overload))
            {
                results[family[site.Location].Group].Add(site);
            }
        }

        return results;
    }

    private static ISymbol OverrideRoot(ISymbol symbol)
    {
        while (symbol.IsOverride)
        {
            ISymbol? parent = symbol switch
            {
                IMethodSymbol method => method.OverriddenMethod,
                IPropertySymbol property => property.OverriddenProperty,
                IEventSymbol @event => @event.OverriddenEvent,
                _ => null,
            };
            if (parent is null)
            {
                break;
            }

            symbol = parent.OriginalDefinition;
        }

        return symbol;
    }

    private async Task<(IReadOnlyList<ISymbol> Symbols, string? Error)> ResolveDeclarationsOnSanitizedAsync(
        Solution solution,
        string trimmedName,
        SymbolFilter filter,
        CancellationToken cancellationToken)
    {
        var (result, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
            sol => SymbolDeclarationResolver.ResolveDeclarationsAsync(
                sol, trimmedName, filter, _logger, _timeProvider, cancellationToken),
            () => _solutionManager.GetSanitizedPublishedSolution(),
            solution,
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static (DocumentId DocumentId, TextSpan Span) GetRequiredDeclaringLocation(
        ISymbol symbol,
        Solution solution,
        string symbolName)
    {
        foreach (var location in symbol.Locations)
        {
            if (!location.IsInSource || location.SourceTree is null)
            {
                continue;
            }

            var document = solution.GetDocument(location.SourceTree);
            if (document is not null)
            {
                return (document.Id, location.SourceSpan);
            }
        }

        throw new InvalidOperationException(
            $"Symbol `{symbolName}` has no in-source declaring document in the current solution snapshot.");
    }

    private static async Task<ISymbol> RemapDeclaredSymbolAsync(
        Solution solution,
        DocumentId documentId,
        string symbolName,
        Func<SyntaxNode, SemanticModel, CancellationToken, ISymbol?> resolve,
        CancellationToken cancellationToken)
    {
        var mapped = solution.GetDocument(documentId)
            ?? throw new InvalidOperationException(
                $"Declaring document for `{symbolName}` is not in the sanitized solution snapshot.");
        var root = await mapped.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Could not build syntax tree for `{symbolName}` in the sanitized solution snapshot.");
        var model = await mapped.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Could not build semantic model for `{symbolName}` in the sanitized solution snapshot.");
        return resolve(root, model, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Symbol `{symbolName}` was not found in the sanitized solution snapshot.");
    }

    private static async Task<ISymbol> RemapSymbolAtPositionAsync(
        Solution solution,
        DocumentId documentId,
        int absolutePosition,
        string symbolName,
        CancellationToken cancellationToken)
    {
        var mapped = solution.GetDocument(documentId)
            ?? throw new InvalidOperationException(
                $"Document for `{symbolName}` is not in the sanitized solution snapshot.");
        var root = await mapped.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Could not build syntax tree for `{symbolName}` in the sanitized solution snapshot.");
        var model = await mapped.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Could not build semantic model for `{symbolName}` in the sanitized solution snapshot.");
        return SourcePositionHelper.GetSymbolAtPosition(model, root, absolutePosition, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Symbol `{symbolName}` was not found at the requested position in the sanitized solution snapshot.");
    }

    private static async Task<TSymbol> RemapDeclaredSymbolAtSpanAsync<TSymbol>(
        Solution solution,
        DocumentId documentId,
        TextSpan span,
        string symbolName,
        CancellationToken cancellationToken)
        where TSymbol : class, ISymbol
    {
        var mapped = solution.GetDocument(documentId)
            ?? throw new InvalidOperationException(
                $"Declaring document for `{symbolName}` is not in the sanitized solution snapshot.");
        var root = await mapped.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Could not build syntax tree for `{symbolName}` in the sanitized solution snapshot.");
        var model = await mapped.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Could not build semantic model for `{symbolName}` in the sanitized solution snapshot.");
        var node = root.FindNode(span, getInnermostNodeForTie: true);
        for (var current = node; current is not null; current = current.Parent)
        {
            if (model.GetDeclaredSymbol(current, cancellationToken) is TSymbol symbol)
            {
                return symbol;
            }
        }

        throw new InvalidOperationException(
            $"Symbol `{symbolName}` was not found in the sanitized solution snapshot.");
    }

    private static string GetTypeKindLabel(INamedTypeSymbol type) =>
        ImplementationListingFormatter.GetTypeKindLabel(type);

    private static IEnumerable<ReferenceLocation> GetBoundSourceReferences(IEnumerable<ReferencedSymbol> references)
    {
        // SymbolFinder also reports candidates for invalid calls such as a wrong argument count.
        // A member group can be a valid reference in nameof even without a selected overload.
        return references
            .SelectMany(reference => reference.Locations)
            .Where(location => location.Location.IsInSource
                && location.Document.FilePath is not null
                && location.CandidateReason is CandidateReason.None or CandidateReason.MemberGroup);
    }

    private static int CountMethodOverloads(IReadOnlyList<ISymbol> symbols)
    {
        if (symbols.Count < 2 || symbols.Any(symbol => symbol is not IMethodSymbol))
        {
            return 0;
        }

        // Declaration IDs encode arity, fully qualified parameter types and by-ref parameters across
        // compilations. Symbol equality would treat the same signature in two target frameworks as two overloads.
        return symbols
            .Select(MethodSignature)
            .Distinct(StringComparer.Ordinal)
            .Count();
    }

    private static string MethodSignature(ISymbol symbol) =>
        symbol.GetDocumentationCommentId() ?? symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);

    private static async Task<string> FormatReferenceSiteAsync(
        ReferenceSite site,
        Dictionary<DocumentId, SourceText>? textByDocument,
        CancellationToken cancellationToken)
    {
        var reference = site.Location;
        var start = reference.Location.GetLineSpan().StartLinePosition;
        string? preview = null;
        if (textByDocument is not null)
        {
            preview = await GetReferenceSourceLineAsync(reference, textByDocument, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(preview))
            {
                preview = "(source line unavailable)";
            }
        }

        var line = NavigationListingHelper.FormatLocationLine(
            reference.Document.FilePath!,
            start.Line + 1,
            start.Character + 1,
            preview);
        var projects = NavigationListingHelper.FormatReferenceProjects(reference.Document, site.Projects);
        return projects is null ? line : $"{line} (Projects: {projects})";
    }

    private static async Task<string> GetReferenceSourceLineAsync(
        ReferenceLocation refLoc,
        Dictionary<DocumentId, SourceText> textByDocument,
        CancellationToken cancellationToken)
    {
        var document = refLoc.Document;
        if (!textByDocument.TryGetValue(document.Id, out var text))
        {
            text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            textByDocument[document.Id] = text;
        }

        return GetSourceLineFromText(text, refLoc.Location.GetLineSpan().StartLinePosition.Line);
    }

    private static async Task<string> GetSourceLineAtAsync(
        Solution solution,
        Location location,
        Dictionary<DocumentId, SourceText> textByDocument,
        CancellationToken cancellationToken)
    {
        if (location.SourceTree is null)
        {
            return string.Empty;
        }

        var document = solution.GetDocument(location.SourceTree);
        if (document is null)
        {
            return string.Empty;
        }

        if (!textByDocument.TryGetValue(document.Id, out var text))
        {
            text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            textByDocument[document.Id] = text;
        }

        return GetSourceLineFromText(text, location.GetLineSpan().StartLinePosition.Line);
    }

    private static string GetSourceLineFromText(SourceText text, int lineIndex)
    {
        if (lineIndex < 0 || lineIndex >= text.Lines.Count)
        {
            return string.Empty;
        }

        return NavigationListingHelper.TruncatePreview(text.Lines[lineIndex].ToString());
    }

    private static string GetEnclosingContext(SyntaxNode? referenceNode)
    {
        if (referenceNode is null)
        {
            return "(context not available)";
        }

        var method = referenceNode.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if (method is not null)
        {
            return ToSingleLine(method.WithBody(null).WithExpressionBody(null).WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken)));
        }

        var ctor = referenceNode.AncestorsAndSelf().OfType<ConstructorDeclarationSyntax>().FirstOrDefault();
        if (ctor is not null)
        {
            return ToSingleLine(ctor.WithBody(null).WithExpressionBody(null).WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken)));
        }

        var property = referenceNode.AncestorsAndSelf().OfType<PropertyDeclarationSyntax>().FirstOrDefault();
        if (property is not null)
        {
            return ToSingleLine(SanitizeProperty(property));
        }

        var field = referenceNode.AncestorsAndSelf().OfType<FieldDeclarationSyntax>().FirstOrDefault();
        if (field is not null)
        {
            return ToSingleLine(field);
        }

        var classDecl = referenceNode.AncestorsAndSelf().OfType<ClassDeclarationSyntax>().FirstOrDefault();
        if (classDecl is not null)
        {
            return $"class {classDecl.Identifier.ValueText}";
        }

        var interfaceDecl = referenceNode.AncestorsAndSelf().OfType<InterfaceDeclarationSyntax>().FirstOrDefault();
        if (interfaceDecl is not null)
        {
            return $"interface {interfaceDecl.Identifier.ValueText}";
        }

        return ToSingleLine(referenceNode);
    }

    private static PropertyDeclarationSyntax SanitizeProperty(PropertyDeclarationSyntax property)
    {
        if (property.AccessorList is null)
        {
            return property;
        }

        var sanitizedAccessors = property.AccessorList.Accessors.Select(accessor =>
            accessor
                .WithBody(null)
                .WithExpressionBody(null)
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken)));

        return property.WithAccessorList(SyntaxFactory.AccessorList(SyntaxFactory.List(sanitizedAccessors)));
    }

    private static string ToSingleLine(SyntaxNode node)
    {
        return node.NormalizeWhitespace(eol: " ", indentation: string.Empty)
            .ToFullString()
            .Trim();
    }

    [McpServerTool(Name = "get_call_graph", Title = "Get method call graph")]
    [Description(
        "Trace callers and callees of a C# method in the loaded workspace. Specify line and column to resolve overloads.")]
    public async Task<string> GetCallGraph(
        [Description(".cs file with the method.")] string filePath,
        [Description("Containing class.")] string className,
        [Description("Method name.")] string methodName,
        [Description("Cap per list.")] int maxNodes = 25,
        [Description("Include external callees.")] bool includeExternalCallees = false,
        [Description("1-based; with column.")] int? line = null,
        [Description("1-based; with line.")] int? column = null,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(GetCallGraph);
        try
        {
            var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath);
            var document = await _solutionManager.FindDocumentAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (document is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, FormatMissingDocument(fullPath));
            }

            var publishedDocument = document;
            var solution = await _solutionManager.GetSanitizedPublishedSolutionAsync(cancellationToken).ConfigureAwait(false)
                ?? publishedDocument.Project.Solution;
            var (build, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                    sol =>
                    {
                        var mapped = sol.GetDocument(publishedDocument.Id)
                            ?? throw new InvalidOperationException(
                                $"Document `{fullPath}` is not in the sanitized solution snapshot.");
                        return CallGraphHelper.TryBuildCallGraphAsync(
                            sol,
                            mapped,
                            className,
                            methodName,
                            maxNodes,
                            includeExternalCallees,
                            line,
                            column,
                            cancellationToken);
                    },
                    () => _solutionManager.GetSanitizedPublishedSolution(),
                    solution,
                    cancellationToken)
                .ConfigureAwait(false);

            if (build.Error is not null || build.Graph is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    build.Error ?? $"Failed to build call graph for `{className}.{methodName}`.");
            }

            return ToolTelemetry.TraceAndReturn(
                toolName,
                _solutionManager.WithSearchCoverage(solution, CallGraphHelper.FormatMarkdown(build.Graph)));
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(toolName, "`get_call_graph` was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetCallGraph failed for {ClassName}.{MethodName}", className, methodName);
            return ToolTelemetry.TraceFailureAndReturn(
                toolName,
                WorkspaceLoadGuidance.FormatCaughtException(ex, $"Failed: {ex.Message}"));
        }
    }

    private string FormatMissingDocument(string fullPath) =>
        _solutionManager.GetCurrentSolution() is { } solution
            ? _solutionManager.WithSearchCoverage(solution, $"Document not in workspace: `{fullPath}`.")
            : _solutionManager.FormatNoPublishedSolutionMessage("Error: No active workspace.");

    private readonly SolutionManager _solutionManager;
    private readonly ILogger<NavigationTools> _logger;
    private readonly TimeProvider _timeProvider;
}
