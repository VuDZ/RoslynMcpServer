using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynMcpServer.Services.Navigation;

internal static class PreprocessorContext
{
    // Roslyn stores excluded source as trivia on a neighboring token. Binding that token can
    // incorrectly return an active declaration or call for an identifier inside an #if block.
    public static bool IsDisabled(SyntaxNode root, int position)
    {
        if (!root.FullSpan.Contains(position))
        {
            return false;
        }

        var trivia = root.FindTrivia(position);
        return trivia.IsKind(SyntaxKind.DisabledTextTrivia)
            || (trivia.IsDirective && trivia.GetStructure() is DirectiveTriviaSyntax { IsActive: false });
    }

    /// <summary>Returns the symbols in effect just before this physical line, including file-local changes.</summary>
    public static IEnumerable<string> GetActiveSymbols(CSharpSyntaxNode root, int lineStart, CancellationToken cancellationToken)
    {
        var symbols = root.SyntaxTree.Options.PreprocessorSymbolNames.ToHashSet(StringComparer.Ordinal);
        for (var directive = root.GetFirstDirective();
            directive is not null && directive.SpanStart < lineStart;
            directive = directive.GetNextDirective())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (directive)
            {
                case DefineDirectiveTriviaSyntax { IsActive: true } define when !define.Name.IsMissing:
                    symbols.Add(define.Name.ValueText);
                    break;
                case UndefDirectiveTriviaSyntax { IsActive: true } undef when !undef.Name.IsMissing:
                    symbols.Remove(undef.Name.ValueText);
                    break;
            }
        }

        return symbols.Order(StringComparer.Ordinal);
    }
}
