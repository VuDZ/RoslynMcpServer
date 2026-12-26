using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.AssemblyResolve;

public sealed class WorkspaceAssemblyResolverTests : IDisposable
{
    private static string RuntimePath => typeof(TimeProvider).Assembly.Location;

    [Fact]
    public async Task Shared_bcl_reference_is_resolved_once_and_names_its_assembly()
    {
        AddProject("First", RuntimePath);
        AddProject("Second", RuntimePath);

        var result = await Tools().GetDecompiledClassSkeleton(fullTypeName: "System.TimeProvider");

        Assert.Contains(typeof(TimeProvider).Assembly.GetName().Name + ", Version=", result);
        Assert.Contains(RuntimePath, result);
        Assert.Contains("public class TimeProvider", result);
        Assert.Contains("GetUtcNow(", result);
    }

    [Fact]
    public async Task Package_type_uses_the_selected_project_only_and_requires_the_exact_name()
    {
        var package = typeof(CSharpCompilation).Assembly.Location;
        AddProject("App", package);
        AddProject("Other", RuntimePath);
        var tools = Tools();
        const string Name = "Microsoft.CodeAnalysis.CSharp.CSharpCompilation";

        var result = await tools.GetDecompiledClassSkeleton(fullTypeName: Name, project: "App");

        Assert.Contains(package, result);
        Assert.Contains("class CSharpCompilation", result);
        Assert.Contains("not found", await tools.GetDecompiledClassSkeleton(fullTypeName: Name, project: "Other"));
        Assert.Contains("not found", await tools.GetDecompiledClassSkeleton(fullTypeName: "CSharpCompilation"));
        Assert.Contains("not found", await tools.GetDecompiledClassSkeleton(fullTypeName: Name.ToLowerInvariant()));
        Assert.Contains("list_projects", await tools.GetDecompiledClassSkeleton(fullTypeName: Name, project: "Ap"));
        Assert.Contains("empty", await tools.GetDecompiledClassSkeleton(fullTypeName: Name, project: " "));
    }

    [Fact]
    public async Task Reference_assembly_supports_nested_generics_and_only_declared_dependencies()
    {
        var path = EmitReference(1);
        AddProject("App", path);

        var result = await Tools().GetDecompiledClassSkeleton(fullTypeName: "Example.Box`1+Nested`1");

        Assert.Contains("Example.Library, Version=1.0.0.0", result);
        Assert.Contains("Value", result);
        Assert.Contains("Unresolved assembly references", result);
        Assert.Contains(typeof(object).Assembly.GetName().Name!, result);
    }

    [Fact]
    public async Task Shared_dll_uses_dependencies_from_matching_projects_and_respects_the_filter()
    {
        var path = EmitReference(1);
        AddProject("First", path);
        var second = AddProject("Second", path);
        var solution = _workspace.CurrentSolution.AddMetadataReference(second, MetadataReference.CreateFromFile(RuntimePath));
        Assert.True(_workspace.TryApplyChanges(solution));
        var tools = Tools();

        var shared = await tools.GetDecompiledClassSkeleton(fullTypeName: "Example.Widget");
        var first = await tools.GetDecompiledClassSkeleton(fullTypeName: "Example.Widget", project: "First");
        var secondOnly = await tools.GetDecompiledClassSkeleton(fullTypeName: "Example.Widget", project: "Second");

        Assert.Contains("Version1(", shared);
        var coreLibrary = typeof(object).Assembly.GetName();
        var reference = $"{coreLibrary.Name} {coreLibrary.Version}";
        Assert.False(shared.Contains(reference, StringComparison.Ordinal), shared);
        Assert.Contains(reference, first);
        Assert.Equal(shared, secondOnly);
    }

    [Fact]
    public async Task Missing_dll_reports_incomplete_coverage_once_for_both_hits_and_misses()
    {
        var path = EmitReference(1);
        var first = AddProject("First", path);
        var second = AddProject("Second", path);
        var missing = MetadataReference.CreateFromImage(
            File.ReadAllBytes(path),
            filePath: Path.Combine(_directory.FullName, "Missing.dll"));
        var solution = _workspace.CurrentSolution.AddMetadataReference(first, missing).AddMetadataReference(second, missing);
        Assert.True(_workspace.TryApplyChanges(solution));
        var tools = Tools();

        var hit = await tools.GetDecompiledClassSkeleton(fullTypeName: "Example.Widget");
        var miss = await tools.GetDecompiledClassSkeleton(fullTypeName: "Example.Missing");

        Assert.Contains("Version1(", hit);
        Assert.Contains("Unreadable assembly references skipped: 1.", hit);
        Assert.Contains("Unreadable assembly references skipped: 1.", miss);
        Assert.DoesNotContain("Missing.dll", miss);
    }

    [Fact]
    public async Task Versions_in_multiple_targets_are_not_chosen_by_project_order()
    {
        var first = EmitReference(1);
        var second = EmitReference(2);
        var path = ProjectPath("Multi");
        AddProject("Multi(net9.0)", first, path);
        AddProject("Multi(net10.0)", second, path);
        var tools = Tools();

        var ambiguous = await tools.GetDecompiledClassSkeleton(fullTypeName: "Example.Widget", project: path);
        var selected = await tools.GetDecompiledClassSkeleton(fullTypeName: "Example.Widget", project: "Multi(net10.0)");

        Assert.Contains("ambiguous", ambiguous);
        Assert.Contains("Multi(net9.0)", ambiguous);
        Assert.Contains("Version=1.0.0.0", ambiguous);
        Assert.Contains("Version=2.0.0.0", ambiguous);
        Assert.Contains(first, ambiguous);
        Assert.Contains(second, ambiguous);
        Assert.Contains("assemblyPath", ambiguous);
        Assert.Contains("project", ambiguous);
        Assert.Contains(second, selected);
        Assert.DoesNotContain(first, selected);
        Assert.Contains("Version2(", selected);
    }

    [Fact]
    public async Task Namesake_projects_require_a_path_and_different_files_of_one_identity_remain_ambiguous()
    {
        var file = EmitReference(1);
        var copy = Path.Combine(_directory.FullName, "copy.dll");
        File.Copy(file, copy);
        AddProject("App", file, ProjectPath("First"));
        AddProject("App", copy, ProjectPath("Second"));
        var tools = Tools();

        Assert.Contains("ambiguous", await tools.GetDecompiledClassSkeleton(fullTypeName: "Example.Widget", project: "App"));
        Assert.Contains("ambiguous", await tools.GetDecompiledClassSkeleton(fullTypeName: "Example.Widget"));
        Assert.Contains(copy, await tools.GetDecompiledClassSkeleton(fullTypeName: "Example.Widget", project: ProjectPath("Second")));
    }

    [Fact]
    public async Task Ambiguity_output_lists_at_most_five_choices()
    {
        var path = EmitReference(1);
        for (int i = 0; i < 7; i++)
        {
            var copy = Path.Combine(_directory.FullName, $"{i}.dll");
            File.Copy(path, copy);
            AddProject($"App{i}", copy);
        }

        var result = await Tools().GetDecompiledClassSkeleton(fullTypeName: "Example.Widget");

        Assert.Contains("7 assemblies", result);
        Assert.Equal(5, result.Split('\n').Count(line => line.Contains("Example.Library", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Using_an_external_type_does_not_compile_the_consumer_projects()
    {
        foreach (var name in new[] { "First", "Second" })
        {
            var id = AddProject(name, RuntimePath);
            _workspace.AddDocument(id, "Consumer.cs", SourceText.From("class Consumer { System.Threading.CancellationToken token; }"));
        }

        var result = await Tools().GetDecompiledClassSkeleton(fullTypeName: "System.Threading.CancellationToken");

        Assert.Contains("IsCancellationRequested", result);
        Assert.All(_workspace.CurrentSolution.Projects, project => Assert.False(project.TryGetCompilation(out _)));
    }

    [Theory]
    [InlineData("namespace Example; class Box<T> { public class Nested<U> { } }", true)]
    [InlineData("namespace Example; class Box<T> { public class Nested { } }", false)]
    [InlineData("namespace Example; class Box<T> { public class nested<U> { } }", false)]
    public async Task Nested_source_types_require_exact_arity_and_case(string source, bool collision)
    {
        var id = AddProject("App", EmitReference(1));
        _workspace.AddDocument(id, "Box.cs", SourceText.From(source));

        var result = await Tools().GetDecompiledClassSkeleton(fullTypeName: "Example.Box`1+Nested`1");

        Assert.Contains(collision ? "get_class_skeleton" : "External assembly", result);
    }

    [Fact]
    public async Task Source_collision_in_a_referenced_project_does_not_run_generators_or_return_an_external_type()
    {
        var analyzer = new UnloadableAnalyzer();
        var library = AddProject("Library", RuntimePath, analyzer: analyzer);
        _workspace.AddDocument(library, "Widget.cs", SourceText.From("namespace Example; public class Widget { }"));
        var app = AddProject("App", EmitReference(1), analyzer: analyzer);
        Assert.True(_workspace.TryApplyChanges(_workspace.CurrentSolution.AddProjectReference(app, new ProjectReference(library))));

        var result = await Tools().GetDecompiledClassSkeleton(fullTypeName: "Example.Widget", project: "App");

        Assert.Contains("Library", result);
        Assert.Contains("get_class_skeleton", result);
        Assert.DoesNotContain("Version1(", result);
        Assert.False(analyzer.Requested);
    }

    [Fact]
    public async Task Missing_workspace_cancellation_and_incompatible_arguments_are_actionable()
    {
        var tools = new CodeAnalysisTools(SolutionManagerTestFactory.Create(), NullLogger<CodeAnalysisTools>.Instance);
        const string Name = "System.TimeProvider";

        Assert.Contains("load_workspace", await tools.GetDecompiledClassSkeleton(fullTypeName: Name));
        Assert.Contains("empty", await tools.GetDecompiledClassSkeleton());
        Assert.Contains("cannot be combined", await tools.GetDecompiledClassSkeleton("A", fullTypeName: Name, project: "P"));
        Assert.Contains("cannot be combined", await tools.GetDecompiledClassSkeleton(assemblyPath: RuntimePath, fullTypeName: Name, project: "P"));
        Assert.Contains("cancelled", await tools.GetDecompiledClassSkeleton(fullTypeName: Name, cancellationToken: new CancellationToken(true)));
    }

    [Fact]
    public async Task Explicit_selection_keeps_standalone_path_precedence_and_workspace_name_lookup()
    {
        var standalone = new CodeAnalysisTools(SolutionManagerTestFactory.Create(), NullLogger<CodeAnalysisTools>.Instance);
        var direct = await standalone.GetDecompiledClassSkeleton("Ignored", RuntimePath, "System.TimeProvider");
        AddProject("App", RuntimePath);
        var named = await Tools().GetDecompiledClassSkeleton(
            typeof(TimeProvider).Assembly.GetName().Name,
            fullTypeName: "System.TimeProvider");

        Assert.Contains("GetUtcNow(", direct);
        Assert.DoesNotContain("External assembly", direct);
        Assert.Equal(direct, named);
    }

    public void Dispose()
    {
        _workspace.Dispose();
        _directory.Delete(recursive: true);
    }

    private CodeAnalysisTools Tools()
    {
        var manager = SolutionManagerTestFactory.Create();
        typeof(SolutionManager).GetField("_solution", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, _workspace.CurrentSolution);
        return new CodeAnalysisTools(manager, NullLogger<CodeAnalysisTools>.Instance);
    }

    private string ProjectPath(string name) => Path.Combine(_directory.FullName, name + ".csproj");

    private ProjectId AddProject(string name, string reference, string? path = null, AnalyzerReference? analyzer = null) =>
        _workspace.AddProject(ProjectInfo.Create(
            ProjectId.CreateNewId(),
            VersionStamp.Create(),
            name,
            name,
            LanguageNames.CSharp,
            filePath: path ?? ProjectPath(name),
            metadataReferences: [MetadataReference.CreateFromFile(reference)],
            analyzerReferences: analyzer is null ? [] : [analyzer])).Id;

    private string EmitReference(int version)
    {
        var path = Path.Combine(_directory.CreateSubdirectory($"v{version}").FullName, "Example.Library.dll");
        var source = $$"""
            [assembly: System.Reflection.AssemblyVersion("{{version}}.0.0.0")]
            namespace Example;
            public class Widget { public int Version{{version}}() => 0; }
            public class Box<T> { public class Nested<U> { public U Value { get; set; } } }
            """;
        var compilation = CSharpCompilation.Create(
            "Example.Library",
            [CSharpSyntaxTree.ParseText(source)],
            [MetadataReference.CreateFromFile(RuntimePath)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var output = File.Create(path);
        var emitted = compilation.Emit(output, options: new EmitOptions(metadataOnly: true, includePrivateMembers: false));
        Assert.True(emitted.Success, string.Join("; ", emitted.Diagnostics));
        return path;
    }

    private sealed class UnloadableAnalyzer : AnalyzerReference
    {
        public bool Requested { get; private set; }
        public override string FullPath => "unloadable";
        public override object Id => FullPath;

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => GetAnalyzersForAllLanguages();
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages()
        {
            Requested = true;
            return [];
        }

        public override ImmutableArray<ISourceGenerator> GetGenerators(string language) => GetGeneratorsForAllLanguages();
        public override ImmutableArray<ISourceGenerator> GetGeneratorsForAllLanguages()
        {
            Requested = true;
            return [];
        }
    }

    private readonly AdhocWorkspace _workspace = new();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("RoslynMcpExternalType");
}
