using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcpServer.Services.Navigation;

internal sealed record ReferenceSite(ReferenceLocation Location, IReadOnlyList<Project> Projects)
{
    public static List<ReferenceSite> Collect(
        IEnumerable<ReferenceLocation> locations,
        Func<ReferenceLocation, string?>? overload = null)
    {
        // A linked document has a different ID in each project. Keep the projects that actually bound
        // this span, since conditional compilation can change the binding in the same source file.
        return GroupBySource(locations, overload)
            .Select(group => new ReferenceSite(
                group.First(),
                group.Select(location => location.Document.Project).DistinctBy(project => project.Id).ToArray()))
            .OrderBy(site => site.Location.Document.FilePath, _pathComparer)
            .ThenBy(site => site.Location.Location.SourceSpan.Start)
            .ThenBy(site => site.Location.Location.SourceSpan.Length)
            .ToList();
    }

    public static int Count(IEnumerable<ReferenceLocation> locations) => GroupBySource(locations).Count();

    private static IEnumerable<IGrouping<(TextSpan Span, string? Overload), ReferenceLocation>> GroupBySource(
        IEnumerable<ReferenceLocation> locations,
        Func<ReferenceLocation, string?>? overload = null) =>
        locations.GroupBy(location => location.Document.FilePath!, _pathComparer)
            .SelectMany(file => file.GroupBy(location => (location.Location.SourceSpan, overload?.Invoke(location))));

    private static readonly StringComparer _pathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
