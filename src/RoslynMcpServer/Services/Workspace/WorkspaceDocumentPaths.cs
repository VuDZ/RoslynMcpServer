using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services.Workspace;

/// <summary>Document IDs in project and document order, scoped to one immutable solution snapshot.</summary>
internal static class WorkspaceDocumentPaths
{
    internal static ILookup<string, DocumentId> Sources(Solution solution, StringComparison comparison) =>
        Get(solution, comparison, sources: true);

    internal static ILookup<string, DocumentId> AdditionalAndConfig(Solution solution, StringComparison comparison) =>
        Get(solution, comparison, sources: false);

    private static ILookup<string, DocumentId> Get(Solution solution, StringComparison comparison, bool sources)
    {
        var indexes = _snapshots.GetOrCreateValue(solution);
        var comparer = StringComparer.FromComparison(comparison);
        lock (indexes)
        {
            if (!indexes.TryGetValue((sources, comparer), out var paths))
            {
                // GetDocumentIdsWithFilePath cannot find every linked spelling of a normalized path,
                // even on an exact hit. The load-time input map can miss later document registrations.
                IEnumerable<TextDocument> documents = sources
                    ? solution.Projects.SelectMany(project => project.Documents)
                    : solution.Projects.SelectMany(project => project.AdditionalDocuments.Concat(project.AnalyzerConfigDocuments));
                paths = documents
                    .Select(document => (Path: InputPathCanon.TryCanonicalize(document.FilePath), document.Id))
                    .Where(entry => entry.Path is not null)
                    .ToLookup(entry => entry.Path!, entry => entry.Id, comparer);
                indexes.Add((sources, comparer), paths);
            }

            return paths;
        }
    }

    private static readonly ConditionalWeakTable<Solution,
        Dictionary<(bool Sources, StringComparer Comparer), ILookup<string, DocumentId>>> _snapshots = new();
}
