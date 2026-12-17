using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Navigation;

public sealed class CompilationContextTests
{
    [Fact]
    public async Task Linked_file_reports_each_projects_effective_symbols_and_keeps_whole_file_diagnostics()
    {
        MsBuildBootstrapper.Register();
        var directory = Directory.CreateTempSubdirectory("CompilationContext-");
        var manager = SolutionManagerTestFactory.Create();
        try
        {
            var path = Path.Combine(directory.FullName, "Shared.cs");
            var project = CreateProjects(directory, path);
            var load = await manager.LoadAndPrepareAsync(project, false, CancellationToken.None);
            Assert.NotNull(load.Solution);
            var tools = new CodeAnalysisTools(manager, NullLogger<CodeAnalysisTools>.Instance);

            var original = await tools.GetDiagnosticsForFile(path, CancellationToken.None);
            Assert.Contains("(CS1030)", original, StringComparison.Ordinal);
            Assert.DoesNotContain("Active symbols", original, StringComparison.Ordinal);
            Assert.Equal(original, await tools.GetDiagnosticsForFile(path));

            var atUndef = await tools.GetDiagnosticsForFile(path, line: 6);
            Assert.Contains("APP", Symbols(atUndef, "App", "active"));
            Assert.DoesNotContain("APP", Symbols(atUndef, "Linked", "active"));

            var first = await tools.GetDiagnosticsForFile(path, line: 8);
            Assert.EndsWith(original, first, StringComparison.Ordinal);
            var app = Symbols(first, "App", "active");
            Assert.Contains("LOCAL", app);
            Assert.DoesNotContain("APP", app);
            Assert.DoesNotContain("OTHER", app);
            var linked = Symbols(first, "Linked", "inactive");
            Assert.Contains("OTHER", linked);
            Assert.DoesNotContain("LOCAL", linked);

            var second = await tools.GetDiagnosticsForFile(path, line: 10);
            Assert.Equal(app, Symbols(second, "App", "inactive"));
            Assert.Equal(linked, Symbols(second, "Linked", "active"));

            var beyondEnd = await tools.GetDiagnosticsForFile(path, line: 99);
            Assert.Contains("past the end of the file", beyondEnd, StringComparison.Ordinal);

            var navigation = new NavigationTools(manager, NullLogger<NavigationTools>.Instance);
            var disabled = await navigation.FindSymbolDefinition("Ping", filePath: path, line: 19);
            Assert.Contains("disabled by conditional compilation", disabled, StringComparison.Ordinal);
            Assert.Contains("Selected project", disabled, StringComparison.Ordinal);

            var references = await navigation.FindSymbolReferences("Ping", filePath: path, line: 15);
            Assert.Contains("No usages found for `Ping`", references, StringComparison.Ordinal);
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Linked_warning_and_line_activity_belong_to_the_selected_project_only()
    {
        MsBuildBootstrapper.Register();
        var directory = Directory.CreateTempSubdirectory("LinkedDiagnostics-");
        var manager = SolutionManagerTestFactory.Create();
        try
        {
            var path = Path.Combine(directory.FullName, "Shared.cs");
            var project = CreateProjects(directory, path);
            var appOnly = Path.Combine(directory.FullName, "AppOnly.cs");
            File.WriteAllText(appOnly, "class AppOnly { }");
            File.WriteAllText(path, """
                #if !APP
                class Shared { }
                #warning Linked only
                #endif
                """);
            var load = await manager.LoadAndPrepareAsync(project, false, CancellationToken.None);
            Assert.NotNull(load.Solution);
            var tools = new CodeAnalysisTools(manager, NullLogger<CodeAnalysisTools>.Instance);

            var app = await tools.GetDiagnosticsForFile(path, project: "app");
            Assert.Equal(CleanReport(path, "App"), app);
            var linked = await tools.GetDiagnosticsForFile(path, project: "Linked/Linked.csproj");
            Assert.StartsWith("Whole-file diagnostics for project `Linked`:", linked, StringComparison.Ordinal);
            Assert.Contains("(CS1030)", linked, StringComparison.Ordinal);
            Assert.Contains("Linked only", linked, StringComparison.Ordinal);
            Assert.DoesNotContain("`App`", linked, StringComparison.Ordinal);
            var linkedPath = Path.Combine(directory.FullName, "Linked", "Linked.csproj");
            Assert.Equal(linked, await tools.GetDiagnosticsForFile(path, project: linkedPath));
            Assert.Equal(app + Environment.NewLine + linked, await tools.GetDiagnosticsForFile(path));

            var atLine = await tools.GetDiagnosticsForFile(path, 2, CancellationToken.None);
            Assert.Contains("APP", Symbols(atLine, "App", "inactive"));
            Assert.DoesNotContain("APP", Symbols(atLine, "Linked", "active"));
            var selected = await tools.GetDiagnosticsForFile(path, line: 2, project: "Linked");
            Assert.DoesNotContain("`App`", selected, StringComparison.Ordinal);
            Assert.DoesNotContain("APP", Symbols(selected, "Linked", "active"));
            Assert.EndsWith(linked, selected, StringComparison.Ordinal);

            var clean = Path.Combine(directory.FullName, "Clean.cs");
            var bothClean = CleanReport(clean, "App") + Environment.NewLine + CleanReport(clean, "Linked");
            Assert.Equal(bothClean, await tools.GetDiagnosticsForFile(clean));
            Assert.Equal($"No compiler errors or warnings found for `{appOnly}`.", await tools.GetDiagnosticsForFile(appOnly));
            var unknown = await tools.GetDiagnosticsForFile(path, project: "Lin");
            Assert.Contains("was not found in the loaded workspace", unknown, StringComparison.Ordinal);
            var nonMember = await tools.GetDiagnosticsForFile(appOnly, project: "Linked");
            Assert.Contains("does not contain", nonMember, StringComparison.Ordinal);
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
            directory.Delete(recursive: true);
        }

        static string CleanReport(string file, string project) =>
            $"Whole-file diagnostics for project `{project}`:{Environment.NewLine}No compiler errors or warnings found for `{file}`.";
    }

    [Fact]
    public void Duplicate_project_names_require_a_path_even_if_only_one_contains_the_file()
    {
        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        var shared = Path.Combine(Path.GetTempPath(), "Shared.cs");
        var first = Path.Combine(Path.GetTempPath(), "First", "App.csproj");
        var second = Path.Combine(Path.GetTempPath(), "Second", "App.csproj");
        foreach (var path in new[] { first, second })
        {
            var project = ProjectInfo.Create(
                ProjectId.CreateNewId(),
                VersionStamp.Create(),
                "App",
                "App",
                LanguageNames.CSharp,
                filePath: path);
            solution = solution.AddProject(project);
        }

        var owner = solution.Projects.Single(project => project.FilePath == first);
        var file = owner.AddDocument("Shared.cs", "", filePath: shared);
        var (documents, error) = LinkedDocumentSelector.Select(file, "APP");
        Assert.Empty(documents);
        Assert.Contains("is ambiguous", error, StringComparison.Ordinal);
        Assert.Contains(first, error, StringComparison.Ordinal);
        Assert.Contains(second, error, StringComparison.Ordinal);

        var (selected, selectionError) = LinkedDocumentSelector.Select(file, first);
        Assert.Null(selectionError);
        Assert.Equal(file.Id, Assert.Single(selected).Id);
        Assert.Contains("does not contain", LinkedDocumentSelector.Select(file, second).Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Line_validation_and_missing_workspace_do_not_produce_a_compilation_context()
    {
        var tools = new CodeAnalysisTools(SolutionManagerTestFactory.Create(), NullLogger<CodeAnalysisTools>.Instance);
        var invalid = await tools.GetDiagnosticsForFile("Sample.cs", line: 0);
        Assert.Contains("Line must be >= 1", invalid, StringComparison.Ordinal);

        var missing = await tools.GetDiagnosticsForFile("Sample.cs", line: 1);
        Assert.Contains("workspace", missing, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Active symbols", missing, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(9)]
    public async Task Disabled_identifier_never_binds_to_the_neighboring_call(int? column)
    {
        using var workspace = new AdhocWorkspace();
        var text = SourceText.From("""
            class Sample
            {
                static int Active() => 1;
                static int Evaluate() =>
            #if FEATURE
                    Disabled()
            #else
                    Active()
            #endif
                    ;
            }
            """);
        var document = workspace.AddProject("Sample", LanguageNames.CSharp)
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddDocument("Sample.cs", text);
        var (symbol, _, error) = await SourcePositionHelper.ResolveSymbolInDocumentAsync(document, "Disabled", 6, column);

        Assert.Null(symbol);
        Assert.NotNull(error);
        Assert.Contains("Line 6 is disabled by conditional compilation", error, StringComparison.Ordinal);
        Assert.Contains("get_diagnostics_for_file", error, StringComparison.Ordinal);
        Assert.Contains("search_code", error, StringComparison.Ordinal);
        var model = await document.GetSemanticModelAsync();
        Assert.NotNull(model);
        var root = await model.SyntaxTree.GetRootAsync();
        Assert.Null(SourcePositionHelper.GetSymbolAtPosition(model, root, text.Lines[5].Start + 8));

        var (active, _, activeError) = await SourcePositionHelper.ResolveSymbolInDocumentAsync(document, "Active", 8, column);
        Assert.Null(activeError);
        Assert.Equal("Active", active?.Name);
    }

    [Fact]
    public void Active_symbols_follow_directive_order_and_casing_without_scanning_strings()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            #define Local
            #undef GLOBAL
            #if OMIT
            #undef Local
            #define IGNORED
            #endif
            class Sample { const string Text = "#define FAKE"; }

            """, new CSharpParseOptions(preprocessorSymbols: ["GLOBAL", "local"]));
        var root = tree.GetCompilationUnitRoot();
        var text = tree.GetText();

        Assert.Equal(["GLOBAL", "local"], PreprocessorContext.GetActiveSymbols(root, 0, CancellationToken.None));
        Assert.Equal(["Local", "local"], PreprocessorContext.GetActiveSymbols(root, text.Lines[7].Start, CancellationToken.None));
    }

    private static string[] Symbols(string report, string project, string activity)
    {
        var prefix = $"- `{project}`: {activity}. Active symbols: ";
        var row = Assert.Single(report.Split(Environment.NewLine), line => line.StartsWith(prefix, StringComparison.Ordinal));
        return row[prefix.Length..].Split(", ");
    }

    private static string CreateProjects(DirectoryInfo directory, string path)
    {
        var project = Path.Combine(directory.FullName, "App.csproj");
        var linked = directory.CreateSubdirectory("Linked");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <DefineConstants>APP</DefineConstants>
              </PropertyGroup>
              <ItemGroup><ProjectReference Include="Linked/Linked.csproj" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(linked.FullName, "Linked.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <Compile Include="../Shared.cs" Link="Shared.cs" />
                <Compile Include="../Clean.cs" Link="Clean.cs" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory.FullName, "Clean.cs"), "class Clean { }");
        File.WriteAllText(path, """
            #if APP
            #define LOCAL
            #else
            #define OTHER
            #endif
            #undef APP
            #if LOCAL
            class First { }
            #else
            class Second { }
            #endif
            #warning Synthetic diagnostic
            class Sample
            {
                static void Ping() { }
                static void Run()
                {
            #if NEVER
                    Ping();
            #endif
                }
            }
            """);
        return project;
    }
}
