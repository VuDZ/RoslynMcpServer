using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services.Navigation;

internal sealed class ImplementationTypeComparer : IEqualityComparer<INamedTypeSymbol>
{
    public static ImplementationTypeComparer Instance { get; } = new();

    public bool Equals(INamedTypeSymbol? x, INamedTypeSymbol? y)
    {
        if (SymbolEqualityComparer.Default.Equals(x, y))
        {
            return true;
        }

        // Linked declarations have different symbols per compilation. An FQN alone would merge
        // unrelated projects, and partial types can list the same source spans in different orders.
        // See docs/field-feedback-2026-12/verification-175/implementations.md.
        return x is not null && y is not null
            && x.TypeKind == y.TypeKind
            && x.Locations.Length > 0 && x.Locations.Length == y.Locations.Length
            && SymbolDeclarationResolver.GetImplementationBaseFqn(x) == SymbolDeclarationResolver.GetImplementationBaseFqn(y)
            && x.Locations.All(left => left.IsInSource && !string.IsNullOrEmpty(left.SourceTree?.FilePath)
                && y.Locations.Any(right => right.IsInSource && left.SourceSpan == right.SourceSpan
                    && _pathComparer.Equals(left.SourceTree.FilePath, right.SourceTree?.FilePath)));
    }

    public int GetHashCode(INamedTypeSymbol type) => HashCode.Combine(type.Name, type.Arity, type.TypeKind);

    private static readonly StringComparer _pathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
