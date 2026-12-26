using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using ResolveResult = RoslynMcpServer.Services.Resolve.AssemblyReferenceResolver.ResolveResult;

namespace RoslynMcpServer.Services.Resolve;

/// <summary>One type lookup and its ILSpy dependencies, confined to file references of the loaded projects.</summary>
internal sealed class WorkspaceAssemblyResolver(CancellationToken cancellationToken) : IAssemblyResolver, IDisposable
{
    internal int UnreadableReferences { get; private set; }

    internal IReadOnlyList<string> UnresolvedReferences => _unresolved.ToArray();

    public IDisposable? BeginSnapshot() => null;

    public MetadataFile? Resolve(IAssemblyReference reference)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_opened)
        {
            if (_dependencies.TryGetValue(reference.FullName, out var path) && path is not null)
            {
                return Open(path);
            }

            _unresolved.Add($"{reference.Name} {reference.Version}");
            return null;
        }
    }

    public Task<MetadataFile?> ResolveAsync(IAssemblyReference reference) => Task.FromResult(Resolve(reference));

    public MetadataFile? ResolveModule(MetadataFile mainModule, string moduleName) => null;

    public Task<MetadataFile?> ResolveModuleAsync(MetadataFile mainModule, string moduleName) =>
        Task.FromResult<MetadataFile?>(null);

    public void Dispose()
    {
        foreach (var file in _opened)
        {
            file.Dispose();
        }
    }

    internal DecompilerTypeSystem CreateTypeSystem(string path) => new(Open(path), this);

    internal async Task<ResolveResult> ResolveTypeAsync(
        Solution? solution,
        string? workspacePath,
        string? project,
        string fullTypeName)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (solution is null || solution.ProjectIds.Count == 0)
        {
            return new(false, null, "Error: call `load_workspace` first or supply `assemblyPath` to a DLL.");
        }

        var (projects, error) = SelectProjects(solution, workspacePath, project);
        if (error is not null)
        {
            return new(false, null, error);
        }

        var files = projects.ToDictionary(item => item, item => GetPaths(item).ToHashSet(InputPathCanon.Comparer));
        var identities = new Dictionary<string, string>(InputPathCanon.Comparer);
        var matches = FindMatches(files, fullTypeName, identities);
        if (matches.Count == 0)
        {
            return new(false, null, $"Type `{fullTypeName}` was not found in the selected projects' file references. "
                + "Check the exact reflection name and target framework, pass `assemblyPath`, or use `get_class_skeleton` for source.");
        }

        if (matches.Count > 1)
        {
            var choices = matches.Take(MaxChoices).Select(match => $"  - {match.Project.Name}: {match.Identity} at `{match.Path}`");
            return new(false, null, $"Type `{fullTypeName}` is ambiguous ({matches.Count} assemblies). "
                + "Narrow by `project` or specify `assemblyPath` alone.\n" + string.Join("\n", choices));
        }

        var source = await FindSourceProjectAsync(solution, projects, fullTypeName).ConfigureAwait(false);
        if (source is not null)
        {
            return new(false, null, $"Type `{fullTypeName}` is declared in workspace project `{source.Name}`. "
                + "Use `get_class_skeleton` for source or pass `assemblyPath` to select the external DLL explicitly.");
        }

        var dll = matches[0].Path;
        // A shared DLL has no preferred project. Resolve dependencies only from its selected contexts.
        var contexts = files.Values.Where(paths => paths.Contains(dll));
        foreach (var path in contexts.SelectMany(paths => paths).Distinct(InputPathCanon.Comparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (identities.TryGetValue(path, out var identity) && !_dependencies.TryAdd(identity, path))
            {
                _dependencies[identity] = null;
            }
        }

        return new(true, dll, null);
    }

    private const int MaxChoices = 5;

    private static (Project[] Projects, string? Error) SelectProjects(
        Solution solution,
        string? workspacePath,
        string? project)
    {
        if (project is null)
        {
            return (solution.Projects.ToArray(), null);
        }

        project = project.Trim();
        if (project.Length == 0)
        {
            return ([], "Error: `project` is empty. Supply a project name or project file path.");
        }

        var directory = Path.GetDirectoryName(solution.FilePath ?? workspacePath);
        var path = InputPathCanon.TryCanonicalize(Path.Combine(directory ?? string.Empty, project));
        var matches = solution.Projects
            .Where(candidate => candidate.Name.Equals(project, StringComparison.OrdinalIgnoreCase)
                || (path is not null && InputPathCanon.Comparer.Equals(path, InputPathCanon.TryCanonicalize(candidate.FilePath))))
            .ToArray();
        if (matches.Length == 0)
        {
            return ([], $"Error: Project `{project}` was not found in the loaded workspace. See `list_projects`.");
        }

        // Several loaded target frameworks of one project share the same project file.
        if (matches.Select(item => InputPathCanon.TryCanonicalize(item.FilePath) ?? item.Id.ToString())
            .Distinct(InputPathCanon.Comparer).Skip(1).Any())
        {
            var choices = matches.Take(MaxChoices).Select(item => item.FilePath ?? item.Name);
            return ([], $"Error: Project `{project}` is ambiguous. Supply a project file path. Matches: {string.Join(", ", choices)}.");
        }

        return (matches, null);
    }

    private static IEnumerable<string> GetPaths(Project project) =>
        project.MetadataReferences.OfType<PortableExecutableReference>()
            .Where(reference => reference.Properties.Kind == MetadataImageKind.Assembly)
            .Select(reference => InputPathCanon.TryCanonicalize(reference.FilePath))
            .OfType<string>();

    private List<Match> FindMatches(
        Dictionary<Project, HashSet<string>> files,
        string fullTypeName,
        Dictionary<string, string> identities)
    {
        var names = fullTypeName.Split('+');
        int separator = names[0].LastIndexOf('.');
        string namespaceName = separator < 0 ? "" : names[0][..separator];
        names[0] = names[0][(separator + 1)..];
        var matches = new List<Match>();
        var seen = new HashSet<string>(InputPathCanon.Comparer);
        foreach (var (project, paths) in files)
        {
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!seen.Add(path))
                {
                    continue;
                }

                try
                {
                    using var file = new PEFile(path, PEStreamOptions.PrefetchMetadata);
                    if (!file.IsAssembly)
                    {
                        UnreadableReferences++;
                        continue;
                    }

                    identities.Add(path, file.FullName);
                    if (DefinesType(file.Metadata, namespaceName, names))
                    {
                        matches.Add(new Match(project, path, file.FullName));
                    }
                }
                catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
                {
                    UnreadableReferences++;
                }
            }
        }

        return matches;
    }

    private bool DefinesType(MetadataReader reader, string namespaceName, string[] names)
    {
        // Compare metadata strings in place. A facade's ExportedType is not a second definition.
        foreach (var handle in reader.TypeDefinitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = reader.GetTypeDefinition(handle);
            if (!reader.StringComparer.Equals(type.Name, names[^1]))
            {
                continue;
            }

            int index = names.Length - 1;
            while (index > 0 && type.IsNested)
            {
                type = reader.GetTypeDefinition(type.GetDeclaringType());
                if (!reader.StringComparer.Equals(type.Name, names[--index]))
                {
                    break;
                }
            }

            if (index == 0 && !type.IsNested && reader.StringComparer.Equals(type.Namespace, namespaceName)
                && reader.StringComparer.Equals(type.Name, names[0]))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<Project?> FindSourceProjectAsync(Solution solution, Project[] projects, string fullTypeName)
    {
        var simpleName = new FullTypeName(fullTypeName).Name;
        var scope = projects.AsEnumerable();
        if (projects.Length < solution.ProjectIds.Count)
        {
            var graph = solution.GetProjectDependencyGraph();
            var dependencies = projects.SelectMany(project => graph.GetProjectsThatThisProjectTransitivelyDependsOn(project.Id));
            scope = scope.Concat(dependencies.Select(solution.GetProject).OfType<Project>()).DistinctBy(project => project.Id);
        }

        foreach (var project in scope)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The string overload may compile every project that uses the identifier. The predicate
            // checks indexed type declarations first. Isolate any hits from generators and dependencies.
            var isolated = project.WithAnalyzerReferences([]).WithProjectReferences([]);
            var declarations = await SymbolFinder.FindSourceDeclarationsAsync(
                isolated,
                candidate => candidate == simpleName,
                SymbolFilter.Type,
                cancellationToken).ConfigureAwait(false);
            if (declarations.Any(type => type.ContainingAssembly.GetTypeByMetadataName(fullTypeName) is not null))
            {
                return project;
            }
        }

        return null;
    }

    private PEFile Open(string path)
    {
        var file = new PEFile(path, PEStreamOptions.PrefetchMetadata);
        _opened.Add(file);
        return file;
    }

    private sealed record Match(Project Project, string Path, string Identity);

    private readonly Dictionary<string, string?> _dependencies = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _unresolved = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PEFile> _opened = [];
}
