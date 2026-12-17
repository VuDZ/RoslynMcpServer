using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services;

/// <summary>One deadline and one set of physical inputs for either search engine.</summary>
internal sealed class CodeSearchSession(
    IReadOnlyList<string> roots,
    IReadOnlySet<string> excludedDirectories,
    (bool IncludeAll, HashSet<string> Extensions) filter,
    int maxScanSeconds,
    TimeProvider clock,
    bool countOnly = false)
{
    internal Guid Id { get; } = Guid.NewGuid();
    internal bool CountOnly { get; } = countOnly;
    internal IReadOnlyList<string> Roots { get; } = roots;
    internal IReadOnlySet<string> ExcludedDirectories { get; } = excludedDirectories;
    internal (bool IncludeAll, HashSet<string> Extensions) Filter { get; } = filter;
    internal IReadOnlyList<string> LinkedFiles { get; private set; } = [];
    internal IReadOnlyList<string> UnavailableLinkedFiles { get; private set; } = [];
    internal TimeProvider Clock { get; } = clock;
    internal TimeSpan Elapsed => Clock.GetElapsedTime(_started);
    internal TimeSpan? Remaining => _timeout - Elapsed;
    internal bool Expired => _timeout is { } timeout && Elapsed >= timeout;

    internal bool ShouldVisitDirectory(string path) =>
        !ExcludedDirectories.Contains(Path.GetFileName(path)) && (_gitScope is null || _gitScope.Directories.Contains(path));

    internal bool Includes(string file) =>
        (Filter.IncludeAll || Filter.Extensions.Contains(Path.GetExtension(file)))
        && (_gitScope is null || _gitScope.Files.Contains(file));

    internal async Task<string?> ApplyGitIgnoreAsync(
        IReadOnlyList<string> existingRoots,
        CancellationToken cancellationToken)
    {
        // Git silently omits missing untracked paths and expands directories. Record stale links as
        // read failures instead. A file that appears there later has never passed the Git filter.
        var available = new List<string>();
        var unavailable = new List<string>();
        foreach (var file in LinkedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Expired)
            {
                return null;
            }

            var target = File.Exists(file) ? available : unavailable;
            target.Add(file);
        }

        LinkedFiles = available;
        UnavailableLinkedFiles = unavailable;
        var scope = new GitSearchScope();
        var error = await scope.PopulateAsync(this, existingRoots, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (error is null && !Expired)
        {
            _gitScope = scope;
            LinkedFiles = LinkedFiles.Where(scope.Files.Contains).ToArray();
        }

        return error;
    }

    internal void IncludeLinkedSources(Solution solution, CancellationToken cancellationToken)
    {
        // A Compile item can be outside every project directory. Adding its parent directory
        // would also search unrelated siblings. Keep only the unique physical document paths.
        var directories = Roots.ToHashSet(InputPathCanon.Comparer);
        var files = new HashSet<string>(InputPathCanon.Comparer);
        foreach (var project in solution.Projects)
        {
            foreach (var document in project.Documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Expired)
                {
                    return;
                }

                var path = document.FilePath;
                if (path is null || !Path.IsPathFullyQualified(path) || !Includes(path))
                {
                    continue;
                }

                if (InputPathCanon.TryCanonicalize(path) is { } file && IsExternalSource(file, directories))
                {
                    files.Add(file);
                }
            }
        }

        LinkedFiles = files.ToArray();
    }

    private bool IsExternalSource(string file, HashSet<string> directories)
    {
        for (var parent = Path.GetDirectoryName(file); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (directories.Contains(parent) || ExcludedDirectories.Contains(Path.GetFileName(parent)))
            {
                return false;
            }
        }

        return true;
    }

    private GitSearchScope? _gitScope;
    private readonly long _started = clock.GetTimestamp();
    private readonly TimeSpan? _timeout = maxScanSeconds > 0 ? TimeSpan.FromSeconds(maxScanSeconds) : null;
}
