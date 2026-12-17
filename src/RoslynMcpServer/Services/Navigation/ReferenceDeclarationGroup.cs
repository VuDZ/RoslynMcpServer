using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcpServer.Services.Navigation;

internal sealed record ReferenceDeclarationGroup(string Label, IReadOnlyList<ISymbol> Symbols)
{
    public static IEnumerable<ReferenceDeclarationGroup> Create(
        Solution solution,
        IEnumerable<ISymbol> symbols,
        CancellationToken cancellationToken)
    {
        foreach (var matches in SymbolDeclarationResolver.GroupByFqn(symbols))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var types = GroupByDeclaringType(matches, cancellationToken);
            var name = $"`{matches.Key}`";
            if (types.Length == 1)
            {
                yield return new ReferenceDeclarationGroup(name, types[0].ToArray());
                continue;
            }

            var contexts = types.ToLookup(group => FormatProjects(solution, group), StringComparer.Ordinal);
            foreach (var context in contexts.OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                // A single project can declare both Driver and Driver<T>, or multiple file-local types.
                var includeSource = context.Count() > 1;
                foreach (var type in context.OrderBy(group => SourceAddress(group.Key), StringComparer.Ordinal))
                {
                    var source = includeSource ? $" at {SourceAddress(type.Key)}" : string.Empty;
                    var label = $"{name} (declared in {context.Key}{source})";
                    yield return new ReferenceDeclarationGroup(label, type.ToArray());
                }
            }
        }
    }

    private static IGrouping<INamedTypeSymbol, ISymbol>[] GroupByDeclaringType(
        IEnumerable<ISymbol> symbols,
        CancellationToken cancellationToken)
    {
        var types = symbols.GroupBy<ISymbol, INamedTypeSymbol>(DeclaringType, SymbolEqualityComparer.Default).ToArray();
        if (types.Length == 1)
        {
            return types;
        }

        // A linked partial declaration can have extra parts in just one project. Requiring identical
        // location sets duplicates its references. Overlap is not transitive, so join all connected
        // declarations before grouping. See docs/field-feedback-2026-12/linked-contexts-176/references.md.
        var parents = new Dictionary<INamedTypeSymbol, INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var owners = new Dictionary<(string Name, TypeKind Kind, string Path, TextSpan Span), INamedTypeSymbol>();
        foreach (var group in types)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = group.Key;
            parents.Add(type, type);
            var name = SymbolDeclarationResolver.GetImplementationBaseFqn(type);
            foreach (var location in type.Locations)
            {
                if (!location.IsInSource || location.SourceTree?.FilePath is not { Length: > 0 } path)
                {
                    continue;
                }

                var sourcePath = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
                var part = (name, type.TypeKind, sourcePath, location.SourceSpan);
                if (!owners.TryAdd(part, type))
                {
                    parents[Root(type)] = Root(owners[part]);
                }
            }
        }

        return symbols.GroupBy<ISymbol, INamedTypeSymbol>(
            symbol => Root(DeclaringType(symbol)),
            SymbolEqualityComparer.Default).ToArray();

        static INamedTypeSymbol DeclaringType(ISymbol symbol) => symbol as INamedTypeSymbol ?? symbol.ContainingType!;

        INamedTypeSymbol Root(INamedTypeSymbol type)
        {
            while (!SymbolEqualityComparer.Default.Equals(type, parents[type]))
            {
                parents[type] = parents[parents[type]];
                type = parents[type];
            }

            return type;
        }
    }

    private static string FormatProjects(Solution solution, IEnumerable<ISymbol> symbols)
    {
        var projects = symbols
            .Select(symbol => solution.GetDocument(symbol.Locations.First(location => location.IsInSource).SourceTree)?.Project)
            .OfType<Project>()
            .DistinctBy(project => project.Id);
        return NavigationListingHelper.FormatProjects(projects, solution.Projects);
    }

    private static string SourceAddress(INamedTypeSymbol type)
    {
        var location = type.Locations.First(location => location.IsInSource);
        var position = location.GetLineSpan().StartLinePosition;
        return $"{location.SourceTree!.FilePath}:{position.Line + 1}:{position.Character + 1}";
    }
}
