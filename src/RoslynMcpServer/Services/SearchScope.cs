using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services;

/// <summary>One explicit scope. Exact files never contribute their containing directories to the walk.</summary>
internal sealed class SearchScope
{
    internal IReadOnlyList<string> Roots { get; private init; } = [];
    internal Solution? Solution { get; private init; }
    internal Project? Project { get; private init; }
    internal string? FilePath { get; private init; }
    internal string? Description => FilePath is not null
        ? $"file `{FilePath}`"
        : Project is not null
            ? $"source documents of project `{Project.Name}`"
            : Solution is not null ? "source documents of the loaded solution" : null;

    internal static SearchScope Select(
        Solution? solution,
        string? workspacePath,
        string? directoryPath,
        bool solutionOnly,
        string? project,
        string[]? directoryPaths,
        string? filePath)
    {
        if (new object?[] { directoryPath, project, directoryPaths, filePath }.Count(value => value is not null)
            + (solutionOnly ? 1 : 0) != 1)
        {
            throw new ArgumentException("Choose exactly one of directoryPath, directoryPaths, filePath, solutionOnly=true or project.");
        }

        var directory = Path.GetDirectoryName(solution?.FilePath ?? workspacePath) ?? Environment.CurrentDirectory;
        if (filePath is not null)
        {
            var file = ResolvePath(filePath, directory);
            if (!File.Exists(file))
            {
                throw new ArgumentException($"File not found or inaccessible: `{filePath}`.");
            }

            return new SearchScope { FilePath = file };
        }

        if (directoryPaths is not null || directoryPath is not null)
        {
            var roots = new HashSet<string>(InputPathCanon.Comparer);
            foreach (var path in directoryPaths ?? [directoryPath!])
            {
                var root = ResolvePath(path, directoryPaths is null ? Environment.CurrentDirectory : directory);
                if (!Directory.Exists(root))
                {
                    throw new ArgumentException($"Directory not found or inaccessible: `{path}`.");
                }

                roots.Add(Path.TrimEndingDirectorySeparator(root));
            }

            if (roots.Count == 0)
            {
                throw new ArgumentException("Provide at least one entry in directoryPaths.");
            }

            return new SearchScope { Roots = roots.ToArray() };
        }

        if (solution is null)
        {
            throw new ArgumentException("No published workspace. Call load_workspace before searching source documents.");
        }

        if (project is null)
        {
            return new SearchScope { Solution = solution };
        }

        var (match, error) = LinkedDocumentSelector.SelectProject(solution, project, workspacePath, suggestNames: true);
        if (match is null)
        {
            throw new ArgumentException(error);
        }

        return new SearchScope { Solution = solution, Project = match };
    }

    private static string? ResolvePath(string? path, string directory) =>
        string.IsNullOrWhiteSpace(path) ? null : InputPathCanon.TryCanonicalize(Path.Combine(directory, path));
}
