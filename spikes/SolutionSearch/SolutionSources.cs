using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;

namespace SolutionSearch;

internal sealed class SolutionSources
{
    internal int Projects { get; private set; }
    internal int OtherProjects { get; private set; }
    internal string SolutionPlatform { get; private init; } = "";
    internal int FailedProjects { get; private set; }
    internal int MissingFiles { get; private set; }
    internal int CompileItems { get; private set; }
    internal int Evaluations { get; private set; }
    internal string[] Paths { get; private set; } = [];
    internal long Bytes => _files.Values.Sum(stamp => stamp.Length);

    internal static SolutionSources Load(Options options)
    {
        var path = options.SolutionPath;
        var solution = SolutionFile.Parse(path);
        string directory = Path.GetDirectoryName(path)!;
        var globals = new Dictionary<string, string>
        {
            ["SolutionDir"] = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
            ["SolutionName"] = Path.GetFileNameWithoutExtension(path),
            ["SolutionFileName"] = Path.GetFileName(path),
            ["SolutionExt"] = Path.GetExtension(path),
            ["SolutionPath"] = path
        };

        using var collection = new ProjectCollection(globals);
        var (name, platform) = ResolveConfiguration(solution, options);
        var sources = new SolutionSources { SolutionPlatform = platform };
        var paths = new HashSet<string>(_pathComparer);
        foreach (var project in solution.ProjectsInOrder)
        {
            if (project.ProjectType == SolutionProjectType.SolutionFolder)
            {
                continue;
            }

            if (!project.AbsolutePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                sources.OtherProjects++;
                continue;
            }

            sources.Collect(project, name, options, collection, paths);
        }

        sources.Snapshot(paths, options.AllowPartial);
        return sources;
    }

    internal void CheckSnapshot()
    {
        foreach (var (path, stamp) in _files)
        {
            var file = new FileInfo(path);
            if (!file.Exists || stamp != (file.Length, file.LastWriteTimeUtc))
            {
                throw new IOException($"Source changed during the benchmark. Discard these results and rerun. {path}");
            }
        }
    }

    private static (string Name, string Platform) ResolveConfiguration(SolutionFile solution, Options options)
    {
        var platforms = solution.SolutionConfigurations
            .Where(item => item.ConfigurationName.Equals(options.Configuration, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (platforms.Length == 0)
        {
            throw new ArgumentException($"Unknown solution configuration '{options.Configuration}'. Use --configuration.");
        }

        string preferred = options.Platform ?? solution.GetDefaultPlatformName();
        var selected = platforms.FirstOrDefault(item =>
            item.PlatformName.Equals(preferred, StringComparison.OrdinalIgnoreCase));
        if (selected is null && options.Platform is not null)
        {
            throw new ArgumentException($"Unknown solution configuration '{options.Configuration}|{preferred}'.");
        }

        selected ??= platforms[0];
        return (selected.ConfigurationName, selected.PlatformName);
    }

    private void Collect(
        ProjectInSolution project,
        string configuration,
        Options options,
        ProjectCollection collection,
        HashSet<string> allPaths)
    {
        var path = project.AbsolutePath;
        Projects++;
        if (Projects % 25 == 0)
        {
            Console.Error.WriteLine($"Evaluating C# project {Projects}...");
        }

        project.ProjectConfigurations.TryGetValue(configuration + "|" + SolutionPlatform, out var mapped);
        string platform = mapped?.PlatformName ?? SolutionPlatform;
        var properties = new Dictionary<string, string>
        {
            ["Configuration"] = mapped?.ConfigurationName ?? configuration,
            ["Platform"] = platform.Equals("Any CPU", StringComparison.OrdinalIgnoreCase) ? "AnyCPU" : platform
        };

        try
        {
            var items = Evaluate(path, collection, properties);
            allPaths.UnionWith(items);
            CompileItems += items.Count;
        }
        catch (Exception ex) when (options.AllowPartial &&
            ex is InvalidProjectFileException or IOException or UnauthorizedAccessException)
        {
            FailedProjects++;
            Console.Error.WriteLine($"Skipping project {path}. {ex.Message}");
        }
        finally
        {
            // Keep the import cache, not hundreds of evaluated project object graphs.
            foreach (var loaded in collection.GetLoadedProjects(path).ToArray())
            {
                collection.UnloadProject(loaded);
            }
        }
    }

    private List<string> Evaluate(string path, ProjectCollection collection, Dictionary<string, string> properties)
    {
        var outer = collection.LoadProject(path, properties, toolsVersion: null);
        Evaluations++;
        var frameworks = outer.GetPropertyValue("TargetFrameworks")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var items = new List<string>();
        if (frameworks.Length == 0)
        {
            AddItems(outer, items);
        }

        foreach (var framework in frameworks)
        {
            var inner = new Dictionary<string, string>(properties) { ["TargetFramework"] = framework };
            AddItems(collection.LoadProject(path, inner, toolsVersion: null), items);
            Evaluations++;
        }

        return items;
    }

    private static void AddItems(Project project, List<string> items)
    {
        foreach (var item in project.GetItems("Compile"))
        {
            var file = item.GetMetadataValue("FullPath");
            if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(file);
            }
        }
    }

    private void Snapshot(HashSet<string> paths, bool allowPartial)
    {
        foreach (var path in paths)
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                if (!allowPartial)
                {
                    throw new FileNotFoundException($"Missing or inaccessible Compile item: {path}");
                }

                MissingFiles++;
                continue;
            }

            _files.Add(path, (file.Length, file.LastWriteTimeUtc));
        }

        if (_files.Count == 0)
        {
            throw new InvalidOperationException("No C# Compile files were found in solution projects.");
        }

        Paths = _files.Keys.Order(StringComparer.Ordinal).ToArray();
    }

    private static readonly StringComparer _pathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Dictionary<string, (long Length, DateTime WriteUtc)> _files = new(_pathComparer);
}
