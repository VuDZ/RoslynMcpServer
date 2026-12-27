using System.Text;
using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services.Navigation;

/// <summary>
/// Formats <c>find_implementations</c> results after SymbolFinder has already run
/// (remap and sanitizer retry stay in the tool method).
/// </summary>
internal static class ImplementationListingFormatter
{
    public static async Task<string> FormatAsync(
        Solution solution,
        string name,
        IReadOnlyList<(INamedTypeSymbol Base, IEnumerable<INamedTypeSymbol> Related)> results,
        bool transitive,
        int maxResults,
        bool preview,
        string? warning,
        CancellationToken cancellationToken)
    {
        var sections = results
            .GroupBy(result => result.Base, ImplementationTypeComparer.Instance)
            .OrderBy(group => SymbolDeclarationResolver.GetImplementationBaseFqn(group.Key), StringComparer.Ordinal)
            .ThenBy(group => group.Key.Locations.FirstOrDefault()?.SourceTree?.FilePath, StringComparer.Ordinal)
            .ToArray();
        var single = sections.Length == 1;
        var unique = new HashSet<INamedTypeSymbol>(ImplementationTypeComparer.Instance);
        var lines = new List<string>();
        var sb = new StringBuilder();
        foreach (var section in sections)
        {
            var type = section.Key;
            var projects = FormatProjects(solution, section.Select(result => result.Base));
            var mode = GetSearchMode(type.TypeKind, transitive);
            var related = section.SelectMany(result => result.Related)
                .GroupBy(symbol => symbol, ImplementationTypeComparer.Instance)
                .OrderBy(group => SymbolDeclarationResolver.GetImplementationBaseFqn(group.Key), StringComparer.Ordinal)
                .ThenBy(group => group.Key.Locations.FirstOrDefault()?.SourceTree?.FilePath, StringComparer.Ordinal)
                .ToArray();

            if (single)
            {
                AppendSingleTypeHeader(sb, name, type, projects, mode, related.Length);
            }
            else
            {
                var fqn = SymbolDeclarationResolver.GetImplementationBaseFqn(type);
                lines.Add($"### `{fqn}` ({GetTypeKindLabel(type)}) — {mode} | Projects: {projects}");
                if (related.Length == 0)
                {
                    lines.Add("(no implementations)");
                }
            }

            var index = 1;
            foreach (var group in related)
            {
                cancellationToken.ThrowIfCancellationRequested();
                unique.Add(group.Key);
                var line = await FormatRelatedTypeAsync(solution, type.TypeKind, group, preview, cancellationToken)
                    .ConfigureAwait(false);
                lines.Add($"{index++}. {line}");
            }
        }

        if (!single)
        {
            sb.AppendLine($"## implementations for `{name}`");
            sb.AppendLine();
            sb.AppendLine($"Found **{sections.Length}** matching base type(s), **{unique.Count}** unique related type(s).");
            sb.AppendLine();
        }

        NavigationListingHelper.AppendCappedLines(sb, lines, maxResults, single ? "type(s)" : "line(s)", warning);
        return sb.ToString().TrimEnd();
    }

    public static string GetTypeKindLabel(INamedTypeSymbol type)
    {
        ArgumentNullException.ThrowIfNull(type);

        return type.TypeKind switch
        {
            TypeKind.Interface => "interface",
            TypeKind.Struct => "struct",
            TypeKind.Class when type.IsRecord => "record",
            TypeKind.Class => type.IsAbstract ? "abstract class" : "class",
            _ => type.TypeKind.ToString().ToLowerInvariant()
        };
    }

    private static void AppendSingleTypeHeader(
        StringBuilder sb,
        string name,
        INamedTypeSymbol type,
        string projects,
        string mode,
        int count)
    {
        sb.AppendLine($"## {mode} for `{name}`");
        sb.AppendLine();
        sb.AppendLine($"**Base symbol:** `{type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}` ({GetTypeKindLabel(type)})");
        sb.AppendLine($"`{type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}` | Projects: {projects}");
        sb.AppendLine();
        sb.AppendLine(count == 0
            ? $"No {mode} were found in the loaded snapshot. Check `get_diagnostics_for_file` for possible binding errors."
            : $"Found **{count}** type(s):");
        sb.AppendLine();
    }

    private static async Task<string> FormatRelatedTypeAsync(
        Solution solution,
        TypeKind baseKind,
        IGrouping<INamedTypeSymbol, INamedTypeSymbol> group,
        bool preview,
        CancellationToken cancellationToken)
    {
        var type = group.Key;
        var display = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var kind = GetTypeKindLabel(type);
        var relation = baseKind == TypeKind.Interface && type.TypeKind != TypeKind.Interface
            ? $"{kind} implementation"
            : $"derived {kind}";
        var prefix = $"`{display}` ({relation}) | Projects: {FormatProjects(solution, group)}";
        var location = type.Locations.FirstOrDefault(location => location.IsInSource && location.SourceTree is not null);
        if (location?.SourceTree is not { } tree)
        {
            return $"{prefix} — (no in-source location)";
        }

        var position = location.GetLineSpan().StartLinePosition;
        string? previewLine = null;
        if (preview)
        {
            var text = await tree.GetTextAsync(cancellationToken).ConfigureAwait(false);
            previewLine = text.Lines[position.Line].ToString();
        }

        var source = NavigationListingHelper.FormatLocationLine(
            tree.FilePath,
            position.Line + 1,
            position.Character + 1,
            previewLine);
        return $"{prefix} — {source}";
    }

    private static string FormatProjects(Solution solution, IEnumerable<INamedTypeSymbol> symbols)
    {
        var projects = symbols
            .Select(symbol => solution.GetDocument(symbol.Locations.FirstOrDefault(location => location.IsInSource)?.SourceTree)?.Project)
            .OfType<Project>()
            .DistinctBy(project => project.Id);
        // A namesake in a separate section or an inactive branch can still make a project name ambiguous.
        var names = NavigationListingHelper.FormatProjects(projects, solution.Projects);
        return names.Length > 0 ? names : "(unknown)";
    }

    private static string GetSearchMode(TypeKind typeKind, bool transitive) => typeKind switch
    {
        TypeKind.Interface => transitive ? "implementations (transitive)" : "direct implementations",
        TypeKind.Class or TypeKind.Struct => transitive ? "derived types (transitive)" : "direct derived types",
        _ => "related types"
    };
}
