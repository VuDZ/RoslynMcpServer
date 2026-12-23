using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Navigation;

[Collection("NavigationOverflowStore")]
public sealed class ReferenceDeclarationGroupTests
{
    [Fact]
    public async Task Same_signature_in_distinct_projects_keeps_each_call_with_its_declaration_on_both_pages()
    {
        MsBuildBootstrapper.Register();
        var root = Directory.CreateTempSubdirectory("ReferenceGroups-").FullName;
        var manager = SolutionManagerTestFactory.Create();
        try
        {
            WriteProjects(root, linkDriver: false);
            File.WriteAllText(Path.Combine(root, "One", "Overload.cs"), """
                namespace Demo;
                internal static partial class Driver { public static void Execute(int value) { } }
                """);
            var load = await manager.LoadAndPrepareAsync(Path.Combine(root, "One", "One.csproj"), false, CancellationToken.None);
            Assert.NotNull(load.Solution);

            var tools = new NavigationTools(manager, NullLogger<NavigationTools>.Instance);
            var first = await tools.FindSymbolReferences("Execute", maxResults: 1, preview: false);
            var rest = await tools.FindSymbolReferences(overflowCursor: Cursor(first));
            AssertPages(root, first, rest);

            first = await tools.FindUsages("Demo.Driver.Execute", maxResults: 1, preview: false);
            rest = await tools.FindUsages("Demo.Driver.Execute", overflowCursor: Cursor(first));
            AssertPages(root, first, rest);
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Extra_partial_in_one_project_keeps_shared_method_and_type_references_in_one_group()
    {
        MsBuildBootstrapper.Register();
        var root = Directory.CreateTempSubdirectory("LinkedPartials-").FullName;
        var manager = SolutionManagerTestFactory.Create();
        try
        {
            WriteProjects(root, linkDriver: true);
            File.WriteAllText(Path.Combine(root, "SharedDriver.cs"), """
                namespace Demo;
                public partial class Driver { public static int Execute() => 3; }
                """);
            File.WriteAllText(Path.Combine(root, "One", "Part.cs"), """
                namespace Demo;
                public partial class Driver { public int Other => 0; }
                """);
            var load = await manager.LoadAndPrepareAsync(Path.Combine(root, "One", "One.csproj"), false, CancellationToken.None);
            Assert.NotNull(load.Solution);

            var tools = new NavigationTools(manager, NullLogger<NavigationTools>.Instance);
            foreach (var (name, column) in new[] { ("Execute", 53), ("Driver", 46) })
            {
                var references = await tools.FindSymbolReferences(name, maxResults: 3, preview: false);
                var usages = await tools.FindUsages(name, maxResults: 3, preview: false);
                foreach (var result in new[] { references, usages })
                {
                    Assert.Contains("Found **1** declaration group(s), **3** location(s)", result, StringComparison.Ordinal);
                    Assert.Contains($"{Path.Combine(root, "One", "Local.cs")}:2:", result, StringComparison.Ordinal);
                    Assert.Contains($"{Path.Combine(root, "Two", "Local.cs")}:2:", result, StringComparison.Ordinal);
                    Assert.Contains($"{Path.Combine(root, "Shared.cs")}:2:{column} (Projects: One, Two)", result, StringComparison.Ordinal);
                }
            }
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Attribute_references_keep_bound_consumers_and_explain_unbound_applications()
    {
        MsBuildBootstrapper.Register();
        var root = Directory.CreateTempSubdirectory("LinkedAttributes-").FullName;
        var manager = SolutionManagerTestFactory.Create();
        try
        {
            var solution = WriteAttributeProjects(root);
            var load = await manager.LoadAndPrepareAsync(solution, false, CancellationToken.None);
            Assert.NotNull(load.Solution);
            var tools = new NavigationTools(manager, NullLogger<NavigationTools>.Instance);
            var shared = Path.Combine(root, "Shared.cs");
            var good = Path.Combine(root, "Good", "Caller.cs");
            var broken = Path.Combine(root, "Broken", "Caller.cs");
            var references = await tools.FindSymbolReferences("Demo.RegisterAttribute");
            Assert.Contains("Found **1** declaration group(s), **2** location(s)", references);
            Assert.Contains($"{Path.Combine(root, "Other", "Caller.cs")}:2:2", references);
            Assert.Contains($"{good}:2:2", references);
            Assert.DoesNotContain(broken, references);
            Assert.Contains("System.Attribute", references);
            Assert.Contains("get_diagnostics_for_file", references);
            Assert.Contains("System.Attribute", await tools.FindUsages("RegisterAttribute"));
            Assert.Contains("System.Attribute", await tools.FindSymbolReferences("RegisterAttribute", shared, 3));

            var argument = await tools.FindSymbolReferences("Demo.Lifetime");
            Assert.Contains($"{broken}:2:11", argument);
            Assert.DoesNotContain("System.Attribute", argument);
            Assert.Contains("Demo.RegisterAttribute..ctor", await tools.FindSymbolDefinition("Register", good, 2));
            var definition = await tools.FindSymbolDefinition("Register", broken, 2);
            var position = await tools.FindSymbolReferences(filePath: broken, line: 2, column: 2);
            foreach (var result in new[] { definition, position })
            {
                Assert.Contains("NotAnAttributeType", result);
                Assert.Contains("System.Attribute", result);
                Assert.Contains("CS0012", result);
                Assert.Contains("get_diagnostics_for_file", result);
                Assert.DoesNotContain("..ctor", result);
            }
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_project_linking_two_partials_joins_only_the_connected_declarations_regardless_of_order()
    {
        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        AddProject("Left", "First.cs");
        AddProject("Right", "Second.cs");
        AddProject("Unrelated", "Third.cs");
        AddProject("Bridge", "First.cs", "Second.cs");

        var (symbols, error) = await SymbolDeclarationResolver.ResolveDeclarationsAsync(solution, "Driver", SymbolFilter.Type);
        Assert.Null(error);
        foreach (var order in new[] { symbols, symbols.Reverse() })
        {
            var groups = ReferenceDeclarationGroup.Create(solution, order, CancellationToken.None).ToArray();
            Assert.Equal(2, groups.Length);
            Assert.Equal("`Demo.Driver` (declared in Bridge, Left, Right)", groups[0].Label);
            Assert.Equal(3, groups[0].Symbols.Count);
            Assert.Equal("`Demo.Driver` (declared in Unrelated)", groups[1].Label);
            Assert.Single(groups[1].Symbols);
        }

        void AddProject(string name, params string[] files)
        {
            var id = ProjectId.CreateNewId();
            solution = solution.AddProject(id, name, name, LanguageNames.CSharp);
            foreach (var file in files)
            {
                solution = solution.AddDocument(
                    DocumentId.CreateNewId(id),
                    file,
                    "namespace Demo; partial class Driver { }",
                    filePath: Path.Combine(Path.GetTempPath(), file));
            }
        }
    }

    [Fact]
    public async Task Linked_generic_and_non_generic_types_in_the_same_project_have_distinct_source_labels()
    {
        using var workspace = new AdhocWorkspace();
        var path = Path.Combine(Path.GetTempPath(), "Types.cs");
        var solution = workspace.CurrentSolution;
        foreach (var name in new[] { "One", "Two" })
        {
            var id = ProjectId.CreateNewId();
            solution = solution.AddProject(id, name, name, LanguageNames.CSharp)
                .AddDocument(DocumentId.CreateNewId(id), "Types.cs", """
                    namespace Demo;
                    class Driver { public void Run() { } }
                    class Driver<T> { public void Run() { } }
                    """, filePath: path);
        }

        var (symbols, error) = await SymbolDeclarationResolver.ResolveDeclarationsAsync(solution, "Run", SymbolFilter.Member);
        Assert.Null(error);
        var groups = ReferenceDeclarationGroup.Create(solution, symbols, CancellationToken.None).ToArray();

        Assert.Equal(2, groups.Length);
        Assert.All(groups, group => Assert.Equal(2, group.Symbols.Count));
        Assert.Equal($"`Demo.Driver.Run` (declared in One, Two at {path}:2:7)", groups[0].Label);
        Assert.Equal($"`Demo.Driver.Run` (declared in One, Two at {path}:3:7)", groups[1].Label);
    }

    private static string WriteAttributeProjects(string root)
    {
        File.WriteAllText(Path.Combine(root, "Shared.cs"), """
            namespace Demo;
            public enum Lifetime { Shared }
            public sealed class RegisterAttribute : System.Attribute
            {
                public RegisterAttribute(Lifetime value) { }
            }
            """);
        var solution = Path.Combine(root, "Demo.slnx");
        File.WriteAllText(solution, """
            <Solution>
              <Project Path="One/One.csproj" />
              <Project Path="Two/Two.csproj" />
              <Project Path="Good/Good.csproj" />
              <Project Path="Other/Other.csproj" />
              <Project Path="Broken/Broken.csproj" />
            </Solution>
            """);
        WriteProject("One");
        WriteProject("Two");
        WriteProject("Good", "One");
        WriteProject("Other", "Two");
        WriteProject("Broken", "One", disableFramework: true);
        return solution;

        void WriteProject(string name, string? library = null, bool disableFramework = false)
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            var item = library is null
                ? """<Compile Include="../Shared.cs" Link="Shared.cs" />"""
                : $"""<ProjectReference Include="../{library}/{library}.csproj" />""";
            File.WriteAllText(Path.Combine(directory, name + ".csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <DisableImplicitFrameworkReferences>{disableFramework}</DisableImplicitFrameworkReferences>
                  </PropertyGroup>
                  <ItemGroup>{item}</ItemGroup>
                </Project>
                """);
            if (library is not null)
            {
                File.WriteAllText(Path.Combine(directory, "Caller.cs"), """
                    using Demo;
                    [Register(Lifetime.Shared)]
                    class Caller { }
                    """);
            }
        }
    }

    private static void WriteProjects(string root, bool linkDriver)
    {
        WriteProject(root, "One", """<ProjectReference Include="../Two/Two.csproj" />""", linkDriver);
        WriteProject(root, "Two", "", linkDriver);
        File.WriteAllText(Path.Combine(root, "Shared.cs"), """
            namespace Demo;
            internal class Shared { public void Run() => Driver.Execute(); }
            """);
    }

    private static void WriteProject(string root, string name, string reference, bool linkDriver)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var driver = linkDriver ? """<Compile Include="../SharedDriver.cs" Link="SharedDriver.cs" />""" : "";
        File.WriteAllText(Path.Combine(directory, name + ".csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                {reference}
                {driver}
                <Compile Include="../Shared.cs" Link="Shared.cs" />
              </ItemGroup>
            </Project>
            """);
        if (!linkDriver)
        {
            File.WriteAllText(Path.Combine(directory, "Driver.cs"), """
                namespace Demo;
                internal static partial class Driver { public static void Execute() { } }
                """);
        }

        File.WriteAllText(Path.Combine(directory, "Local.cs"), """
            namespace Demo;
            internal class Local { public void Run() => Driver.Execute(); }
            """);
    }

    private static string Cursor(string page) => page.Split('`').Single(part => Guid.TryParseExact(part, "N", out _));

    private static void AssertPages(string root, string first, string rest)
    {
        const string FirstLabel = "`Demo.Driver.Execute` (declared in One)";
        const string SecondLabel = "`Demo.Driver.Execute` (declared in Two)";
        Assert.Contains("Found **2** declaration group(s), **4** location(s)", first, StringComparison.Ordinal);
        Assert.Contains($"{FirstLabel} (method, 2 overloads, 2 location(s))", first, StringComparison.Ordinal);
        Assert.Contains($"{SecondLabel} (method, 2 location(s))", first, StringComparison.Ordinal);
        Assert.Contains("Showing 1 of 4 location(s)", first, StringComparison.Ordinal);
        Assert.Contains($"{FirstLabel} {Path.Combine(root, "One", "Local.cs")}:2:", first, StringComparison.Ordinal);
        Assert.Contains($"{SecondLabel} {Path.Combine(root, "Two", "Local.cs")}:2:", rest, StringComparison.Ordinal);

        var shared = $"{Path.Combine(root, "Shared.cs")}:2:53";
        Assert.Contains($"{FirstLabel} {shared} (Projects: One)", rest, StringComparison.Ordinal);
        Assert.Contains($"{SecondLabel} {shared} (Projects: Two)", rest, StringComparison.Ordinal);
    }
}
