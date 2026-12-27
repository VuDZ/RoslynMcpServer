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

    internal static (Project? Project, string? Error) SelectProject(
        Solution solution,
        string project,
        string? workspacePath,
        bool suggestNames = false)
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
            return (null, suggestNames
                ? ProjectNotFound(solution, project)
                : $"Project `{project}` was not found in the loaded workspace. See `list_projects`.");
        }

        if (matches.Length > 1)
        {
            return (null, $"Project `{project}` is ambiguous. Supply a unique name or project path. "
                + FormatMatches(matches, suggestNames ? SuggestionLimit : matches.Length));
        }

        return (matches[0], null);
    }

    private const int SuggestionLimit = 5;

    internal static string ProjectNotFound(Solution solution, string project)
    {
        var message = $"Project `{project}` was not found in the loaded workspace.";
        var candidates = solution.Projects
            .Where(candidate => candidate.Name.StartsWith(project + ".", StringComparison.OrdinalIgnoreCase)
                || candidate.Name.StartsWith(project + " (", StringComparison.OrdinalIgnoreCase))
            .OrderBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.FilePath, StringComparer.Ordinal)
            .ToArray();
        return candidates.Length switch
        {
            0 => message + " See `list_projects`.",
            1 => message + $" Try `project={candidates[0].Name}`.",
            _ => message + " Choose an exact name or project path. " + FormatMatches(candidates, SuggestionLimit),
        };
    }

    private static string FormatMatches(Project[] matches, int limit)
    {
        var choices = matches.Take(limit).Select(match => $"{match.Name} ({match.FilePath ?? match.Id.ToString()})");
        var more = matches.Length > limit ? $" See `list_projects` for {matches.Length - limit} more." : string.Empty;
        return $"Matches: {string.Join(", ", choices)}.{more}";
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
