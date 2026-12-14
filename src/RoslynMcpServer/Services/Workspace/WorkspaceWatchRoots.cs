namespace RoslynMcpServer.Services.Workspace;

/// <summary>
/// Minimal set of solution and project directories for watching and searching.
/// Keep unrelated roots separate even when they share an ancestor.
/// </summary>
internal static class WorkspaceWatchRoots
{
    internal static IReadOnlyList<string> Compute(string? loadedFilePath, IEnumerable<string?>? projectFilePaths)
    {
        var directories = new HashSet<string>(InputPathCanon.Comparer);
        TryAddDirectory(directories, loadedFilePath);
        if (projectFilePaths is not null)
        {
            foreach (var projectFilePath in projectFilePaths)
            {
                TryAddDirectory(directories, projectFilePath);
            }
        }

        return directories
            .Where(directory => !HasAncestor(directory, directories))
            .Order(InputPathCanon.Comparer)
            .ToArray();
    }

    private static bool HasAncestor(string directory, HashSet<string> directories)
    {
        // Check complete path segments so a sibling like "repo-other" stays independent of "repo".
        for (var parent = Path.GetDirectoryName(directory); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (directories.Contains(parent))
            {
                return true;
            }
        }

        return false;
    }

    private static void TryAddDirectory(HashSet<string> directories, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(filePath.Trim()));
            if (!string.IsNullOrEmpty(directory))
            {
                directories.Add(directory);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            // An invalid project path must not prevent discovery for the remaining projects.
        }
    }
}
