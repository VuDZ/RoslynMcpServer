using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace RoslynMcpServer.Services.Navigation;

internal static class DefinitionSuggestions
{
    public static bool IsSimpleName(string name) =>
        !name.Contains('.') && !name.StartsWith("global::", StringComparison.Ordinal);

    public static async Task<IReadOnlyList<ISymbol[]>> FindAsync(
        Solution solution,
        string name,
        SymbolKind? kind,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var query = SymbolDeclarationResolver.NormalizeFqn(name);
        if (query.Length < 3 || !IsSimpleName(name))
        {
            return [];
        }

        var filter = kind switch
        {
            null => SymbolFilter.Type | SymbolFilter.Member,
            SymbolKind.NamedType => SymbolFilter.Type,
            _ => SymbolFilter.Member,
        };
        var initials = query.ToUpperInvariant();
        bool Matches(string candidate) =>
            candidate.Length >= query.Length
            && (candidate.Contains(query, StringComparison.OrdinalIgnoreCase) || MatchesInitials(candidate, initials));

        List<(string Fqn, SymbolKind Kind, int Rank, List<ISymbol> Symbols)> best = [];
        foreach (var project in solution.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var found = await SymbolFinder.FindSourceDeclarationsAsync(project, Matches, filter, cancellationToken)
                .ConfigureAwait(false);
            if (!found.Any())
            {
                continue;
            }

            // Regrouping all previous symbols per project would be quadratic for linked files.
            var groups = best.ToDictionary(group => (group.Fqn, group.Kind));
            foreach (var symbol in found)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((kind is not null && symbol.Kind != kind)
                    || !symbol.Locations.Any(location => location.IsInSource && location.SourceTree is not null))
                {
                    continue;
                }

                var fqn = SymbolDeclarationResolver.GetSymbolFqn(symbol);
                if (groups.TryGetValue((fqn, symbol.Kind), out var group))
                {
                    group.Symbols.Add(symbol);
                }
                else
                {
                    groups.Add((fqn, symbol.Kind), (fqn, symbol.Kind, Rank(symbol.Name, query, initials), [symbol]));
                }
            }

            best = groups.Values
                .OrderBy(group => group.Rank)
                .ThenBy(group => group.Symbols[0].Name.Length)
                .ThenBy(group => group.Fqn, StringComparer.Ordinal)
                .ThenBy(group => group.Kind)
                .Take(Math.Min(maxResults, 5))
                .ToList();
        }

        return best.Select(group => group.Symbols.ToArray()).ToArray();
    }

    private static int Rank(string candidate, string query, string initials)
    {
        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        // All initials (ICPR) are more specific than an incidental substring (ClassicProject).
        if (MatchesInitials(candidate, initials, exact: true))
        {
            return 1;
        }

        return candidate.Contains(query, StringComparison.OrdinalIgnoreCase) ? 2 : 3;
    }

    private static bool MatchesInitials(string candidate, string initials, bool exact = false)
    {
        var matched = 0;
        for (var i = 0; i < candidate.Length; i++)
        {
            if (i > 0 && !char.IsUpper(candidate[i]) && candidate[i - 1] != '_')
            {
                continue;
            }

            if (matched < initials.Length && char.ToUpperInvariant(candidate[i]) == initials[matched])
            {
                matched++;
            }
            else if (exact)
            {
                return false;
            }
        }

        return matched == initials.Length;
    }
}
