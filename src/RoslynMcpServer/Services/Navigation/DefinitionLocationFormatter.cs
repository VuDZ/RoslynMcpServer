using System.Text;
using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services.Navigation;

/// <summary>
/// Formats in-source definition locations for <c>find_symbol_definition</c>
/// (minimally qualified display, FQN, file, 1-based line and column).
/// </summary>
internal static class DefinitionLocationFormatter
{
    public static IEnumerable<(ISymbol Symbol, Location? Location, string Projects)> GroupLocations(
        Solution solution,
        IEnumerable<ISymbol> symbols)
    {
        // Linked files produce a symbol per compilation. Path alone would collapse partial declarations,
        // and a short display name would hide different parameter types selected by conditional imports.
        var locations = symbols.SelectMany(symbol => symbol.Locations
            .Where(location => location.IsInSource && location.SourceTree is not null)
            .DefaultIfEmpty()
            .Select(location => (Symbol: symbol, Location: location)));
        var groups = locations.GroupBy(item => (
            item.Location?.SourceTree?.FilePath,
            item.Location?.SourceSpan,
            item.Symbol.Kind,
            Signature: item.Symbol.ToDisplayString(SignatureFormat)));

        foreach (var group in groups)
        {
            var first = group.First();
            var projects = group
                .Select(item => solution.GetDocument(item.Location?.SourceTree)?.Project)
                .OfType<Project>()
                .DistinctBy(project => project.Id);
            var projectNames = NavigationListingHelper.FormatProjects(projects);
            if (projectNames.Length == 0)
            {
                projectNames = $"(unknown project, assembly {first.Symbol.ContainingAssembly?.Name ?? "unknown"})";
            }

            yield return (first.Symbol, first.Location, projectNames);
        }
    }

    public static string FormatSuggestions(Solution solution, IReadOnlyList<ISymbol[]> groups)
    {
        if (groups.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine().AppendLine("Suggestions only (no exact match):");
        foreach (var group in groups)
        {
            // One example location per name, even for overloads and partial types.
            var (symbol, location, projects) = GroupLocations(solution, group)
                .OrderBy(item => item.Location?.SourceTree?.FilePath, StringComparer.Ordinal)
                .ThenBy(item => item.Location?.SourceSpan.Start)
                .ThenBy(item => item.Projects, StringComparer.Ordinal)
                .First();
            var fqn = SymbolDeclarationResolver.GetSymbolFqn(symbol);
            var position = location!.GetLineSpan();
            sb.AppendLine($"- {GetKind(symbol)} `{fqn}` | Projects: {projects} | `{position.Path}:{position.StartLinePosition.Line + 1}`");
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatLocation(
        ISymbol symbol,
        Location location,
        string? previewSourceLine = null,
        string? projects = null)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentNullException.ThrowIfNull(location);

        var sb = new StringBuilder();
        AppendLocation(sb, symbol, location, previewSourceLine, projects);
        return sb.ToString().TrimEnd();
    }

    public static string FormatNoSourceLocations(ISymbol symbol)
    {
        ArgumentNullException.ThrowIfNull(symbol);

        var sb = new StringBuilder();
        AppendNoSourceLocations(sb, symbol);
        return sb.ToString().TrimEnd();
    }

    public static void AppendLocation(
        StringBuilder sb,
        ISymbol symbol,
        Location location,
        string? previewSourceLine = null,
        string? projects = null)
    {
        ArgumentNullException.ThrowIfNull(sb);
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentNullException.ThrowIfNull(location);

        var display = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var fqn = SymbolDeclarationResolver.GetSymbolFqn(symbol);
        var path = location.SourceTree?.FilePath ?? "(unknown)";
        var linePos = location.GetLineSpan().StartLinePosition;

        sb.AppendLine($"Symbol: {display}");
        sb.AppendLine($"  Kind: {GetKind(symbol)}");
        sb.AppendLine($"  Full name: {fqn}");
        if (projects is not null)
        {
            sb.AppendLine($"  Projects: {projects}");
        }
        sb.AppendLine($"  File: {path}");
        sb.AppendLine($"  Line: {linePos.Line + 1}");
        sb.AppendLine($"  Column: {linePos.Character + 1}");
        if (previewSourceLine is not null)
        {
            sb.AppendLine($"  Source: `{NavigationListingHelper.EscapeMdBackticks(NavigationListingHelper.TruncatePreview(previewSourceLine))}`");
        }

        sb.AppendLine();
    }

    public static void AppendNoSourceLocations(StringBuilder sb, ISymbol symbol)
    {
        ArgumentNullException.ThrowIfNull(sb);
        ArgumentNullException.ThrowIfNull(symbol);

        var display = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        sb.AppendLine($"Symbol: {display}");
        sb.AppendLine($"  Kind: {GetKind(symbol)}");
        sb.AppendLine($"  Full name: {SymbolDeclarationResolver.GetSymbolFqn(symbol)}");
        sb.AppendLine("  (no in-source locations — metadata or implicit declaration only)");
        sb.AppendLine("  For references, call `find_symbol_references` with the same `filePath`, `line` and `column`.");
        sb.AppendLine();
    }

    private static string GetKind(ISymbol symbol) =>
        symbol is INamedTypeSymbol type ? $"Type ({type.TypeKind})" : symbol.Kind.ToString();

    private static readonly SymbolDisplayFormat SignatureFormat = SymbolDisplayFormat.CSharpErrorMessageFormat
        .AddMemberOptions(SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeRef)
        .AddKindOptions(SymbolDisplayKindOptions.IncludeTypeKeyword);
}
