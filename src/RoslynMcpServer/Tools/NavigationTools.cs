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
        "Find semantic references to a specific C# declaration or overload by file and position. Also accepts a unique declaration in a file or a name/FQN. "
        + "Requires a loaded workspace. Linked sites appear once per group. Unbound calls may be missing. "
        + "Check the caller with get_diagnostics_for_file. Use overflowCursor for more results.")]
    public async Task<string> FindSymbolReferences(
        [Description("Simple name or exact FQN (no global:: or ()). Optional with filePath+line+column. Case-insensitive across the solution, case-sensitive in a file.")]
        string? symbolName = null,
        [Description("Optional .cs. Omit for solution-wide search. Required with line. Without line: unique declaration (error if several).")]
        string? filePath = null,
        [Description("Optional 1-based line. Requires filePath and either column or symbolName.")]
        int? line = null,
        [Description("1-based column. With line, omit only if symbolName matches exactly one identifier on that line.")]
        int? column = null,
        [Description("Listing cap 1–500. Default 50 / ROSLYN_MCP_MAX_RESULTS / RoslynMcp.jsonc max-results; explicit wins.")]
        int? maxResults = null,
        [Description("True: append source line (max 400 chars). Omit → RoslynMcp.jsonc preview, else false.")]
        bool? preview = null,
        [Description("Next in-memory overflow chunk; does not start a new search.")]
        string? overflowCursor = null,
        [Description("Requires filePath. Keep direct receivers of class virtual/override/abstract methods. Cross-project types match by FQN.")]
        bool directOnly = false,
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

            if (ValidateNameOrPosition(symbolName, filePath, line, column) is { } selectionError)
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

            var publishedDocument = document;
            var solution = await _solutionManager.GetSanitizedPublishedSolutionAsync(cancellationToken).ConfigureAwait(false)
                ?? publishedDocument.Project.Solution;
            document = solution.GetDocument(publishedDocument.Id) ?? publishedDocument;
            var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
            var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken);
            if (semanticModel is null || syntaxRoot is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    $"Could not build semantic model for file: `{fullPath}`.");
            }

            int? positionAbsolute = null;
            if (line is int lineNumber)
            {
                var (positionSymbol, position, positionError) = await SourcePositionHelper
                    .ResolveSymbolInDocumentAsync(document, trimmedName, lineNumber, column, cancellationToken)
                    .ConfigureAwait(false);
                if (positionError is not null)
                {
                    return ToolTelemetry.TraceFailureAndReturn(toolName, positionError);
                }

                if (positionSymbol is null || position is null)
                {
                    return ToolTelemetry.TraceFailureAndReturn(
                        toolName,
                        $"Unable to resolve symbol `{trimmedName}` at line {lineNumber} in `{fullPath}`.");
                }

                positionAbsolute = position.AbsolutePosition;
                if (trimmedName.Length == 0)
                {
                    trimmedName = positionSymbol.Name;
                }
            }
            else
            {
                var fileMatches = FileDeclarationCollector.Collect(
                    syntaxRoot,
                    semanticModel,
                    trimmedName,
                    cancellationToken);
                if (fileMatches.Count == 0)
                {
                    return ToolTelemetry.TraceFailureAndReturn(
                        toolName,
                        FileDeclarationCollector.FormatNotFound(trimmedName, fullPath));
                }

                if (fileMatches.Count > 1)
                {
                    return ToolTelemetry.TraceFailureAndReturn(
                        toolName,
                        FileDeclarationCollector.FormatAmbiguity(trimmedName, fullPath, fileMatches));
                }
            }

            ISymbol? requestedSymbol = null;
            var (references, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                async sol =>
                {
                    ISymbol mappedSymbol;
                    if (positionAbsolute is int absolutePosition)
                    {
                        mappedSymbol = await RemapSymbolAtPositionAsync(
                            sol,
                            publishedDocument.Id,
                            absolutePosition,
                            trimmedName,
                            cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        mappedSymbol = await RemapDeclaredSymbolAsync(
                            sol,
                            publishedDocument.Id,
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
                    $"No usages found for `{trimmedName}`.{Environment.NewLine}{ReferenceCoverageNote}");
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
            sb.AppendLine($"Found {sites.Count} usages for '{trimmedName}':");
            if (filter.Note is not null)
            {
                sb.AppendLine();
                sb.AppendLine(filter.Note);
            }

            if (requestedSymbol is IMethodSymbol)
            {
                sb.AppendLine(ReferenceCoverageNote);
            }

            sb.AppendLine();
            NavigationListingHelper.AppendCappedLines(sb, lines, resolvedMax, "location(s)");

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
        "Find where a C# symbol is declared in the loaded workspace. Search by name and optional symbolKind, or use a unique file declaration or position. "
        + "Linked declarations share one entry with kind, projects, column and FQN. Use overflowCursor for more results.")]
    public async Task<string> FindSymbolDefinition(
        [Description("Name. Optional with filePath+line+column. Case-insensitive across the solution, case-sensitive in a file.")]
        string? symbolName = null,
        [Description("Optional .cs. Omit for solution-wide. Required with line. Without line: unique declaration.")]
        string? filePath = null,
        [Description("Optional 1-based line. Requires filePath and either column or symbolName.")]
        int? line = null,
        [Description("1-based column. With line, omit only if symbolName matches exactly one identifier on that line.")]
        int? column = null,
        [Description("Cap 1–500. Default 50 / ROSLYN_MCP_MAX_RESULTS / RoslynMcp.jsonc max-results; explicit wins.")]
        int? maxResults = null,
        [Description("True: append source line (max 400 chars). Omit → RoslynMcp.jsonc preview, else false.")]
        bool? preview = null,
        [Description("Next in-memory overflow chunk; no new search.")]
        string? overflowCursor = null,
        [Description("Solution-wide only: type, method, property, field or event.")] string? symbolKind = null,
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

            if (ValidateNameOrPosition(symbolName, filePath, line, column) is { } selectionError)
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
            if (symbolKind is not null && (requestedKind is null || hasFilePath))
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
            if (hasFilePath)
            {
                var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath!);
                var document = await _solutionManager.FindDocumentAsync(fullPath, cancellationToken).ConfigureAwait(false);
                if (document is null)
                {
                    return ToolTelemetry.TraceFailureAndReturn(
                        nameof(FindSymbolDefinition),
                        $"Could not resolve Roslyn document for file: `{fullPath}`.");
                }

                var publishedDocument = document;
                document = solution.GetDocument(publishedDocument.Id) ?? publishedDocument;

                if (line is int lineNumber)
                {
                    var (positionSymbol, position, positionError) = await SourcePositionHelper
                        .ResolveSymbolInDocumentAsync(document, trimmedName, lineNumber, column, cancellationToken)
                        .ConfigureAwait(false);
                    if (positionError is not null)
                    {
                        return ToolTelemetry.TraceFailureAndReturn(nameof(FindSymbolDefinition), positionError);
                    }

                    if (positionSymbol is null || position is null)
                    {
                        return ToolTelemetry.TraceFailureAndReturn(
                            nameof(FindSymbolDefinition),
                            $"Unable to resolve symbol `{trimmedName}` at line {lineNumber} in `{fullPath}`.");
                    }

                    var (definitionSymbol, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                        async sol =>
                        {
                            var mapped = await RemapSymbolAtPositionAsync(
                                sol,
                                publishedDocument.Id,
                                position.AbsolutePosition,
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
                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                    var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                    if (semanticModel is null || syntaxRoot is null)
                    {
                        return ToolTelemetry.TraceFailureAndReturn(
                            nameof(FindSymbolDefinition),
                            $"Could not build semantic model for file: `{fullPath}`.");
                    }

                    var fileMatches = FileDeclarationCollector.Collect(
                        syntaxRoot,
                        semanticModel,
                        trimmedName,
                        cancellationToken);
                    if (fileMatches.Count == 0)
                    {
                        return ToolTelemetry.TraceFailureAndReturn(
                            nameof(FindSymbolDefinition),
                            FileDeclarationCollector.FormatNotFound(trimmedName, fullPath));
                    }

                    if (fileMatches.Count > 1)
                    {
                        return ToolTelemetry.TraceFailureAndReturn(
                            nameof(FindSymbolDefinition),
                            FileDeclarationCollector.FormatAmbiguity(trimmedName, fullPath, fileMatches));
                    }

                    symbols = [fileMatches[0].Symbol];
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
                    return ToolTelemetry.TraceFailureAndReturn(
                        nameof(FindSymbolDefinition),
                        _solutionManager.WithDiskSyncNotes(resolveError));
                }

                symbols = declarations.Where(s => requestedKind is null || s.Kind == requestedKind).ToList();
                if (symbols.Count == 0)
                {
                    var kind = symbolKind?.Trim() ?? "type or member";
                    return ToolTelemetry.TraceAndReturn(
                        nameof(FindSymbolDefinition),
                        _solutionManager.WithDiskSyncNotes(
                            $"Symbol `{trimmedName}` was not found in the current solution (no matching {kind} declarations)."));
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
            sb.AppendLine($"Found {locationLines.Count} declaration {entryLabel} matching `{trimmedName}` ({symbols.Count} Roslyn symbol(s)).");
            if (!hasFilePath && requestedKind is null && symbols.Any(symbol => symbol.Kind != symbols[0].Kind))
            {
                sb.AppendLine("Use `symbolKind` to narrow the results to type, method, property, field or event.");
            }
            sb.AppendLine();
            NavigationListingHelper.AppendCappedLines(sb, locationLines, resolvedMax, "location(s)");

            return ToolTelemetry.TraceAndReturn(
                toolName,
                _solutionManager.WithDiskSyncNotes(sb.ToString().TrimEnd()));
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
        "Find semantic uses of a C# symbol by simple name or exact FQN across the loaded workspace. "
        + "Lists all matching declaration groups. Unbound calls may be missing. Use find_implementations for type hierarchies.")]
    public async Task<string> FindUsages(
        [Description("Simple name (case-insensitive) or exact FQN (Namespace.Type or Namespace.Type.Member; no global::, no ()).")]
        string symbolName,
        [Description("Listing cap 1–500. Default 50 / ROSLYN_MCP_MAX_RESULTS / RoslynMcp.jsonc max-results; explicit wins.")]
        int? maxResults = null,
        [Description("True: append source line (max 400 chars). Omit → RoslynMcp.jsonc preview, else false.")]
        bool? preview = null,
        [Description("Next in-memory overflow chunk; does not start a new search.")]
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
                return ToolTelemetry.TraceFailureAndReturn(toolName, "Error: `symbolName` is empty.");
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
        "Find types that implement an interface or derive from a base type in the loaded workspace. "
        + "Short names return one section per base. Use a qualified name to select one. Optional maxResults/preview/overflowCursor.")]
    public async Task<string> FindImplementations(
        [Description("Simple name or exact qualified declaration name, e.g. Demo.IProvider<T>.")]
        string symbolName,
        [Description("When true (default), include indirect implementations and derived types.")]
        bool transitive = true,
        [Description("Listing cap 1–500. Default 50 / ROSLYN_MCP_MAX_RESULTS / RoslynMcp.jsonc max-results; explicit wins.")]
        int? maxResults = null,
        [Description("True: append source line (max 400 chars). Omit → RoslynMcp.jsonc preview, else false.")]
        bool? preview = null,
        [Description("Next in-memory overflow chunk; does not start a new search.")]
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
                return ToolTelemetry.TraceFailureAndReturn(toolName, "Error: `symbolName` is empty.");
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
                    _solutionManager.WithDiskSyncNotes(resolveError));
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
                    $"No type declaration named `{trimmedName}` was found in the current solution.");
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

            var (sectionResults, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                    async sol =>
                    {
                        var results = new List<(
                            INamedTypeSymbol MappedType,
                            string SearchMode,
                            List<INamedTypeSymbol> Related)>();

                        foreach (var baseDecl in baseDeclLocations)
                        {
                            var mappedType = await RemapDeclaredSymbolAtSpanAsync<INamedTypeSymbol>(
                                sol,
                                baseDecl.DocumentId,
                                baseDecl.Span,
                                trimmedName,
                                cancellationToken).ConfigureAwait(false);

                            IEnumerable<INamedTypeSymbol> related;
                            string searchMode;
                            switch (mappedType.TypeKind)
                            {
                                case TypeKind.Interface:
                                    related = await SymbolFinder.FindImplementationsAsync(
                                        mappedType, sol, transitive, projects: null, cancellationToken)
                                        .ConfigureAwait(false);
                                    searchMode = ImplementationListingFormatter.GetSearchMode(
                                        TypeKind.Interface, transitive);
                                    break;
                                case TypeKind.Class:
                                case TypeKind.Struct:
                                    related = await SymbolFinder.FindDerivedClassesAsync(
                                        mappedType, sol, transitive, projects: null, cancellationToken)
                                        .ConfigureAwait(false);
                                    searchMode = ImplementationListingFormatter.GetSearchMode(
                                        mappedType.TypeKind, transitive);
                                    break;
                                default:
                                    related = [];
                                    searchMode = ImplementationListingFormatter.GetSearchMode(
                                        mappedType.TypeKind, transitive);
                                    break;
                            }

                            var ordered = related
                                .Distinct(SymbolEqualityComparer.Default)
                                .Cast<INamedTypeSymbol>()
                                .OrderBy(
                                    t => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                                    StringComparer.Ordinal)
                                .ToList();

                            results.Add((mappedType, searchMode, ordered));
                        }

                        return results;
                    },
                    () => _solutionManager.GetSanitizedPublishedSolution(),
                    solution,
                    cancellationToken)
                .ConfigureAwait(false);

            var textByDocument = resolvedPreview ? new Dictionary<DocumentId, SourceText>() : null;
            var sections = new List<ImplementationListingFormatter.BaseSection>(sectionResults.Count);
            foreach (var (mappedType, searchMode, related) in sectionResults)
            {
                var relatedLines = new List<ImplementationListingFormatter.RelatedTypeLine>(related.Count);
                foreach (var type in related)
                {
                    string? previewLine = null;
                    if (resolvedPreview && textByDocument is not null)
                    {
                        var location = type.Locations.FirstOrDefault(
                            l => l.IsInSource && l.SourceTree?.FilePath is not null);
                        if (location is not null)
                        {
                            previewLine = await GetSourceLineAtAsync(
                                    solution,
                                    location,
                                    textByDocument,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            if (string.IsNullOrEmpty(previewLine))
                            {
                                previewLine = "(source line unavailable)";
                            }
                        }
                    }

                    relatedLines.Add(ImplementationListingFormatter.ToRelatedTypeLine(type, previewLine));
                }

                sections.Add(
                    new ImplementationListingFormatter.BaseSection(
                        SymbolDeclarationResolver.GetImplementationBaseFqn(mappedType),
                        ImplementationListingFormatter.GetTypeKindLabel(mappedType),
                        searchMode,
                        mappedType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                        mappedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        relatedLines));
            }

            var sb = new StringBuilder();
            if (sections.Count == 1)
            {
                var section = sections[0];
                ImplementationListingFormatter.AppendSingleTypeHeader(sb, trimmedName, section);

                if (section.RelatedTypes.Count == 0)
                {
                    sb.AppendLine($"No {section.SearchMode} were found in the solution.");
                    return ToolTelemetry.TraceAndReturn(toolName, sb.ToString().TrimEnd());
                }

                sb.AppendLine($"Found **{section.RelatedTypes.Count}** type(s):");
                sb.AppendLine();
                var lines = ImplementationListingFormatter.BuildNumberedRelatedLines(section.RelatedTypes);
                NavigationListingHelper.AppendCappedLines(sb, lines, resolvedMax, "type(s)");
                return ToolTelemetry.TraceAndReturn(toolName, sb.ToString().TrimEnd());
            }

            var totalRelated = sectionResults
                .SelectMany(section => section.Related)
                .Distinct(SymbolEqualityComparer.Default)
                .Count();
            ImplementationListingFormatter.AppendMultiTypeHeader(sb, trimmedName, sections.Count, totalRelated);
            var multiLines = ImplementationListingFormatter.BuildMultiSectionLines(sections);
            NavigationListingHelper.AppendCappedLines(sb, multiLines, resolvedMax, "line(s)");
            return ToolTelemetry.TraceAndReturn(toolName, sb.ToString().TrimEnd());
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

    private static string? ValidateNameOrPosition(string? symbolName, string? filePath, int? line, int? column)
    {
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
            return ToolTelemetry.TraceFailureAndReturn(toolName, _solutionManager.WithDiskSyncNotes(resolveError));
        }

        if (symbols.Count == 0)
        {
            return ToolTelemetry.TraceAndReturn(
                toolName,
                _solutionManager.WithDiskSyncNotes(
                    $"No declarations named `{trimmedName}` were found in the current solution.{Environment.NewLine}{ReferenceCoverageNote}"));
        }

        // Capture declaring locations on the resolve snapshot; remap before SymbolFinder on any retry snapshot.
        var groups = SymbolDeclarationResolver.GroupByFqn(symbols);
        var groupDeclLocations = groups
            .Select(g => (
                Fqn: g.Key,
                Symbols: g.ToList(),
                DeclaringLocations: g.Select(s => GetRequiredDeclaringLocation(s, solution, trimmedName)).ToList()))
            .ToList();

        var (groupResults, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                async sol =>
                {
                    var results = new List<(string Fqn, IReadOnlyList<ISymbol> Symbols, List<ReferenceSite> Locations)>();
                    foreach (var group in groupDeclLocations)
                    {
                        var locations = new List<ReferenceLocation>();
                        foreach (var declaringLocation in group.DeclaringLocations)
                        {
                            var mappedSymbol = await RemapDeclaredSymbolAtSpanAsync<ISymbol>(
                                sol,
                                declaringLocation.DocumentId,
                                declaringLocation.Span,
                                trimmedName,
                                cancellationToken).ConfigureAwait(false);
                            var references = await SymbolFinder.FindReferencesAsync(mappedSymbol, sol, cancellationToken)
                                .ConfigureAwait(false);
                            locations.AddRange(GetBoundSourceReferences(references));
                        }

                        results.Add((group.Fqn, group.Symbols, ReferenceSite.Collect(locations)));
                    }

                    return results;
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

        foreach (var (fqn, groupSymbols, locations) in groupResults)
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
                $"- `{fqn}` ({kindLabel}"
                + (overloadCount > 1 ? $", {overloadCount} overloads" : string.Empty)
                + $", {locations.Count} location(s))");
        }

        sb.AppendLine();

        if (totalLocations == 0 || symbols.Any(symbol => symbol is IMethodSymbol))
        {
            sb.AppendLine(ReferenceCoverageNote);
            sb.AppendLine();
        }

        if (totalLocations == 0)
        {
            sb.AppendLine("No in-source references were returned.");
            return ToolTelemetry.TraceAndReturn(toolName, _solutionManager.WithDiskSyncNotes(sb.ToString().TrimEnd()));
        }

        var textByDocument = preview ? new Dictionary<DocumentId, SourceText>() : null;
        var lines = new List<string>(totalLocations);

        foreach (var (fqn, _, locations) in groupResults)
        {
            foreach (var site in locations)
            {
                var location = await FormatReferenceSiteAsync(site, textByDocument, cancellationToken).ConfigureAwait(false);
                lines.Add($"- `{fqn}` {location}");
            }
        }

        NavigationListingHelper.AppendCappedLines(sb, lines, maxResults, "location(s)");

        return ToolTelemetry.TraceAndReturn(toolName, _solutionManager.WithDiskSyncNotes(sb.ToString().TrimEnd()));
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
            .Select(symbol => symbol.GetDocumentationCommentId() ?? symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat))
            .Distinct(StringComparer.Ordinal)
            .Count();
    }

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

            return ToolTelemetry.TraceAndReturn(toolName, CallGraphHelper.FormatMarkdown(build.Graph));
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
        _solutionManager.HasPublishedSemanticSnapshot
            ? $"Document not in workspace: `{fullPath}`."
            : _solutionManager.FormatNoPublishedSolutionMessage("Error: No active workspace.");

    private readonly SolutionManager _solutionManager;
    private readonly ILogger<NavigationTools> _logger;
    private readonly TimeProvider _timeProvider;
}
