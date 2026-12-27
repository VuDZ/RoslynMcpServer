using System.IO.Enumeration;
using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services;

/// <summary>Count all matches but retain only the first page after the requested physical path.</summary>
internal sealed class FileNameListing
{
    internal int Count { get; private set; }
    internal bool HasMore { get; private set; }
    internal IReadOnlyCollection<string> Paths => _page;
    internal string? Next => HasMore ? _page.Max : null;

    internal FileNameListing(string filePattern, string? after, int limit)
    {
        _mask = filePattern.StartsWith("**/", StringComparison.Ordinal) ? filePattern[3..] : filePattern;
        if (string.IsNullOrWhiteSpace(_mask) || _mask is "." or ".." || _mask.AsSpan().ContainsAny("/\\\0"))
        {
            throw new ArgumentException("Use a file name or mask with * or ?, optionally prefixed by **/.");
        }

        if (after is not null && !Path.IsPathFullyQualified(after))
        {
            throw new ArgumentException("Use the full path from the previous page for `after`.");
        }

        _after = after is null ? null : Path.GetFullPath(after);
        _limit = limit;
    }

    internal void Consider(string path)
    {
        if (!FileSystemName.MatchesSimpleExpression(_mask, Path.GetFileName(path), OperatingSystem.IsWindows()))
        {
            return;
        }

        lock (_page)
        {
            Count++;
            if (_after is not null && InputPathCanon.Comparer.Compare(path, _after) <= 0)
            {
                return;
            }

            _page.Add(path);
            if (_page.Count > _limit)
            {
                HasMore = true;
                _page.Remove(_page.Max!);
            }
        }
    }

    internal static string Owners(Solution solution, string path)
    {
        var sources = WorkspaceDocumentPaths.Sources(solution, InputPathCanon.Comparison);
        var other = WorkspaceDocumentPaths.AdditionalAndConfig(solution, InputPathCanon.Comparison);
        var projects = sources[path].Concat(other[path])
            .Select(id => id.ProjectId)
            .Distinct()
            .Select(id => solution.GetProject(id)!);
        return NavigationListingHelper.FormatProjects(projects);
    }

    private readonly string _mask;
    private readonly string? _after;
    private readonly int _limit;
    private readonly SortedSet<string> _page = new(InputPathCanon.Comparer);
}
