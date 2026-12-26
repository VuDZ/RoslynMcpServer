using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcpServer.Services.Workspace;

/// <summary>
/// Replaces the text of additional files and analyzer configs that are already documents.
/// The replacement stays on the published snapshot. <see cref="Workspace.TryApplyChanges"/> is not used:
/// it rewrites an additional file and throws for an analyzer config.
/// </summary>
internal static class WorkspaceNonCSharpDiskSync
{
    public static async Task<IReadOnlyList<KeyValuePair<string, SourceText>>> ReadUpdatesAsync(
        Solution solution,
        IReadOnlyCollection<string> paths,
        StringComparison pathComparison,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(paths);

        var updates = new List<KeyValuePair<string, SourceText>>();
        ILookup<string, DocumentId>? documents = null;
        foreach (var rawPath in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = InputPathCanon.TryCanonicalize(rawPath);
            if (fullPath is null || !File.Exists(fullPath))
            {
                continue;
            }

            documents ??= WorkspaceDocumentPaths.AdditionalAndConfig(solution, pathComparison);
            if (!documents.Contains(fullPath))
            {
                continue;
            }

            var encoding = SourceTextEncoding.ForDiskPath(fullPath);
            string diskText;
            try
            {
                diskText = await File.ReadAllTextAsync(fullPath, encoding, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (documents[fullPath].All(id =>
                    Matches(solution.GetAdditionalDocument(id) ?? solution.GetAnalyzerConfigDocument(id)!, diskText)))
            {
                continue;
            }

            updates.Add(new KeyValuePair<string, SourceText>(fullPath, SourceText.From(diskText, encoding)));
        }

        return updates;
    }

    public static Solution Apply(
        Solution solution,
        IReadOnlyDictionary<string, SourceText> texts,
        StringComparison pathComparison)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Count == 0)
        {
            return solution;
        }

        var documents = WorkspaceDocumentPaths.AdditionalAndConfig(solution, pathComparison);
        var current = solution;
        foreach (var pair in texts)
        {
            current = ApplyPath(current, documents[pair.Key], pair.Value);
        }

        return current;
    }

    public static bool HasDocument(Solution solution, string fullPath, StringComparison pathComparison) =>
        WorkspaceDocumentPaths.AdditionalAndConfig(solution, pathComparison).Contains(fullPath);

    internal static Solution ApplyPath(Solution solution, IEnumerable<DocumentId> ids, SourceText text)
    {
        foreach (var id in ids)
        {
            var additional = solution.GetAdditionalDocument(id);
            var document = additional ?? solution.GetAnalyzerConfigDocument(id)!;
            if (Matches(document, text.ToString()))
            {
                continue;
            }

            solution = additional is null
                ? solution.WithAnalyzerConfigDocumentText(id, text)
                : solution.WithAdditionalDocumentText(id, text);
        }

        return solution;
    }

    private static bool Matches(TextDocument document, string text) =>
        document.TryGetText(out var existing) && string.Equals(existing.ToString(), text, StringComparison.Ordinal);
}
