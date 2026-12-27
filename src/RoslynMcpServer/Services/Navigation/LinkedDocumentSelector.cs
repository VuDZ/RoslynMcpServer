using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services.Navigation;

internal static class LinkedDocumentSelector
{
    internal static (Document[] Documents, string? Error) Select(
        Document document,
        string? project,
        string? workspacePath = null)
    {
        var documents = GetContexts(document);
        if (documents.Length == 0)
        {
            return ([], $"No C# project contains `{document.FilePath ?? document.Name}`.");
        }

        if (project is null)
        {
            return (documents, null);
        }

        var (match, error) = SelectProject(document.Project.Solution, project, workspacePath);
        if (match is null)
        {
            return ([], $"Error: {error}");
        }

        var selected = documents.FirstOrDefault(file => file.Project.Id == match.Id);
        if (selected is null)
        {
            var choices = NavigationListingHelper.FormatProjects(documents.Select(file => file.Project));
            return ([], $"Error: Project `{project}` does not contain `{document.FilePath ?? document.Name}`. Choose from: {choices}.");
        }

        return ([selected], null);
    }

    internal static (Project? Project, string? Error) SelectProject(Solution solution, string project, string? workspacePath)
    {
        project = project.Trim();
        if (project.Length == 0)
        {
            return (null, "`project` is empty. Supply a project name or project file path.");
        }

        // Resolve against the whole workspace first. A namesake that does not contain this file
        // still makes a name ambiguous. See docs/field-feedback-2026-12/linked-contexts-176/diagnostics.md.
        var directory = Path.GetDirectoryName(solution.FilePath ?? workspacePath);
        var path = InputPathCanon.TryCanonicalize(Path.Combine(directory ?? string.Empty, project));
        var matches = solution.Projects
            .Where(candidate => candidate.Name.Equals(project, StringComparison.OrdinalIgnoreCase)
                || (path is not null && InputPathCanon.Comparer.Equals(path, InputPathCanon.TryCanonicalize(candidate.FilePath))))
            .ToArray();

        if (matches.Length == 0)
        {
            return (null, $"Project `{project}` was not found in the loaded workspace. See `list_projects`.");
        }

        if (matches.Length > 1)
        {
            var choices = matches.Select(match => $"{match.Name} ({match.FilePath ?? match.Id.ToString()})");
            return (null, $"Project `{project}` is ambiguous. Supply a unique name or project path. Matches: {string.Join(", ", choices)}.");
        }

        return (matches[0], null);
    }

    private static Document[] GetContexts(Document document)
    {
        var solution = document.Project.Solution;
        IEnumerable<DocumentId> ids = document.FilePath is { } path
            ? solution.GetDocumentIdsWithFilePath(path)
            : [document.Id];
        return ids.Select(id => solution.GetDocument(id))
            .OfType<Document>()
            .Where(file => file.Project.Language == LanguageNames.CSharp
                && InputPathCanon.Comparer.Equals(file.FilePath, document.FilePath))
            .DistinctBy(file => file.Project.Id)
            .OrderBy(file => file.Project.Name, StringComparer.Ordinal)
            .ThenBy(file => file.Project.FilePath, StringComparer.Ordinal)
            .ToArray();
    }
}
