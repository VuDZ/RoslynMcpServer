using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services.Navigation;

internal sealed record FileSymbolSelection(Document Document, ISymbol Symbol, int? AbsolutePosition)
{
    public string ProjectNote => SourcePositionHelper.FormatProjectNote(Document);

    public static async Task<(FileSymbolSelection? Selection, string? Error)> ResolveAsync(
        Document document,
        string? workspacePath,
        string? project,
        string symbolName,
        int? line,
        int? column,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (documents, error) = LinkedDocumentSelector.Select(document, project, workspacePath);
        if (error is not null)
        {
            return (null, error);
        }

        var matches = new List<FileSymbolSelection>();
        string? disabledError = null;
        foreach (var context in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line is int lineNumber)
            {
                var (symbol, position, positionError, disabled) = await SourcePositionHelper
                    .ResolveInContextAsync(context, symbolName, lineNumber, column, cancellationToken)
                    .ConfigureAwait(false);
                if (symbol is not null && position is not null)
                {
                    matches.Add(new FileSymbolSelection(context, symbol, position.AbsolutePosition));
                }
                else if (disabled)
                {
                    disabledError ??= positionError;
                }
                else
                {
                    error ??= positionError;
                }

                continue;
            }

            var root = await context.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var model = await context.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (root is null || model is null)
            {
                return (null, $"Could not build semantic model for file: `{context.FilePath}`.");
            }

            var declarations = FileDeclarationCollector.Collect(root, model, symbolName, cancellationToken);
            if (declarations.Count > 1)
            {
                return (null, FileDeclarationCollector.FormatAmbiguity(symbolName, context.FilePath ?? context.Name, declarations)
                    + SourcePositionHelper.FormatProjectNote(context));
            }

            if (declarations.Count == 1)
            {
                matches.Add(new FileSymbolSelection(context, declarations[0].Symbol, null));
            }
        }

        return ChooseMatch(matches, document, symbolName, error ?? disabledError);
    }

    private static (FileSymbolSelection? Selection, string? Error) ChooseMatch(
        List<FileSymbolSelection> matches,
        Document document,
        string symbolName,
        string? failure)
    {
        if (matches.Count == 0)
        {
            return (null, failure ?? FileDeclarationCollector.FormatNotFound(symbolName, document.FilePath ?? document.Name));
        }

        var first = matches[0];
        if (matches.Skip(1).Any(match => !Equivalent(first.Symbol, match.Symbol)))
        {
            var choices = matches.Select(match => match.FormatChoice());
            return (null, $"Ambiguous: different symbols in `{document.FilePath}`. "
                + "Pass `project` with an exact project name or project file path."
                + Environment.NewLine + string.Join(Environment.NewLine, choices));
        }

        return (first, null);
    }

    private string FormatChoice()
    {
        var path = Document.Project.FilePath is { } file ? $" (`{file}`)" : string.Empty;
        return $"- `{Document.Project.Name}`{path}: `{Symbol.ToDisplayString(_signatureFormat)}`";
    }

    private static bool Equivalent(ISymbol left, ISymbol right)
    {
        if (SymbolEqualityComparer.Default.Equals(left, right))
        {
            return true;
        }

        // Linked declarations belong to different compilations. A signature alone would also match
        // unrelated declarations, while a shared span alone misses conditional parameter aliases.
        // See docs/field-feedback-2026-12/linked-contexts-176/positions.md.
        if (left.Kind != right.Kind || left.ToDisplayString(_signatureFormat) != right.ToDisplayString(_signatureFormat))
        {
            return false;
        }

        if (left.Locations.Any(location => location.IsInSource))
        {
            return left.Locations.Length == right.Locations.Length
                && left.Locations.All(source => source.IsInSource && !string.IsNullOrEmpty(source.SourceTree?.FilePath)
                    && right.Locations.Any(target => target.IsInSource && source.SourceSpan == target.SourceSpan
                        && InputPathCanon.Comparer.Equals(source.SourceTree.FilePath, target.SourceTree?.FilePath)));
        }

        return !right.Locations.Any(location => location.IsInSource)
            && left.ContainingAssembly is { } assembly && assembly.Identity.Equals(right.ContainingAssembly?.Identity)
            && left.GetDocumentationCommentId() is { } id && id == right.GetDocumentationCommentId();
    }

    private static readonly SymbolDisplayFormat _signatureFormat = SymbolDisplayFormat.CSharpErrorMessageFormat
        .AddMemberOptions(SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeRef)
        .AddLocalOptions(SymbolDisplayLocalOptions.IncludeType)
        .AddKindOptions(SymbolDisplayKindOptions.IncludeTypeKeyword);
}
