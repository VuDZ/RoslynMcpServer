using System.Text;
using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services.Workspace;

internal static class ProjectGraphReport
{
    internal const int DefaultPageSize = 100;

    internal static string Overview(Solution solution, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        foreach (var project in solution.Projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dependencies = project.ProjectReferences
                .Select(reference => solution.GetProject(reference.ProjectId)?.Name ?? reference.ProjectId.ToString())
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            sb.AppendLine($"{project.Name} -> {(dependencies.Count == 0 ? "(none)" : string.Join(", ", dependencies))}");
        }

        return sb.ToString().TrimEnd();
    }

    internal static (Project? Selected, string Text) ForProject(
        Solution solution,
        string? workspacePath,
        string filter,
        bool includeDocuments,
        bool includeMetadataReferences,
        int offset,
        int pageSize,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(workspacePath) ?? string.Empty;
        var path = InputPathCanon.TryCanonicalize(Path.Combine(directory, filter));
        var matches = solution.Projects
            .Where(project => project.Name.Equals(filter, StringComparison.OrdinalIgnoreCase)
                || (path is not null && InputPathCanon.Comparer.Equals(path, InputPathCanon.TryCanonicalize(project.FilePath))))
            .ToArray();

        if (matches.Length == 0)
        {
            return (null, $"Error: Project `{filter}` was not found in the loaded workspace. See `list_projects`.");
        }

        if (matches.Length > 1)
        {
            var message = $"Error: Project `{filter}` is ambiguous. Supply a unique name or project path.";
            return (null, FormatPage(
                message,
                [("Matches", matches.Select(Describe))],
                offset,
                pageSize,
                cancellationToken));
        }

        var selected = matches[0];
        var sections = GetSections(selected, includeDocuments, includeMetadataReferences);
        return (selected, FormatPage($"Project: {Describe(selected)}", sections, offset, pageSize, cancellationToken));
    }

    private static string Describe(Project project) => $"{project.Name} ({project.FilePath ?? "unknown path"})";

    private static IEnumerable<(string Label, IEnumerable<string> Rows)> GetSections(
        Project project,
        bool includeDocuments,
        bool includeMetadataReferences)
    {
        var graph = project.Solution.GetProjectDependencyGraph();
        var dependencies = graph.GetProjectsThatThisProjectDirectlyDependsOn(project.Id);
        var dependents = graph.GetProjectsThatDirectlyDependOnThisProject(project.Id);
        yield return ("Direct dependencies", dependencies.Select(DescribeProject));
        yield return ("Direct dependents", dependents.Select(DescribeProject));

        if (includeDocuments)
        {
            yield return ("Source documents", project.Documents.Select(document => document.FilePath ?? document.Name));
        }

        if (includeMetadataReferences)
        {
            yield return ("Metadata references", project.MetadataReferences.Select(reference => reference.Display ?? "(unknown)"));
        }

        string DescribeProject(ProjectId id) => Describe(project.Solution.GetProject(id)!);
    }

    private static string FormatPage(
        string header,
        IEnumerable<(string Label, IEnumerable<string> Rows)> sections,
        int offset,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder().AppendLine(header);
        var total = 0;
        var shown = 0;
        foreach (var (label, rows) in sections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = rows.Order(StringComparer.Ordinal).ToArray();
            sb.AppendLine($"{label} ({items.Length}):");
            var skip = Math.Max(0, offset - total);
            foreach (var item in items.Skip(skip).Take(pageSize - shown))
            {
                sb.AppendLine($"- {item}");
                shown++;
            }

            total += items.Length;
        }

        sb.Append($"Showing {shown} of {total} rows at offset {offset}.");
        if (offset + shown < total)
        {
            sb.Append($" Continue with the same options and `offset={offset + shown}`.");
        }

        return sb.ToString();
    }
}
