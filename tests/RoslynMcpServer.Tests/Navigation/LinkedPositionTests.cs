using Microsoft.CodeAnalysis;
using Xunit;

namespace RoslynMcpServer.Tests.Navigation;

[Collection("NavigationOverflowStore")]
public sealed class LinkedPositionTests : IClassFixture<ReferenceWorkspaceFixture>
{
    public LinkedPositionTests(ReferenceWorkspaceFixture workspace)
    {
        _workspace = workspace;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_active_project_is_selected_unless_explicitly_overridden(bool definition)
    {
        var (line, _) = _workspace.Position("Second;");
        var automatic = await SearchAsync(definition, "Second", _workspace.SharedPath, line);
        Assert.Contains("Selected project: `Linked`", automatic, StringComparison.Ordinal);
        Assert.DoesNotContain("disabled", automatic, StringComparison.Ordinal);
        Assert.Contains(definition ? "Full name: Demo.Second" : "usages for 'Second'", automatic, StringComparison.Ordinal);

        var disabled = await SearchAsync(definition, "Second", _workspace.SharedPath, line, "App");
        Assert.Contains("disabled by conditional compilation", disabled, StringComparison.Ordinal);
        Assert.Contains("Selected project: `App`", disabled, StringComparison.Ordinal);

        var missing = await SearchAsync(definition, "Missing", _workspace.SharedPath, line);
        Assert.Contains("was not found as an identifier", missing, StringComparison.Ordinal);
        Assert.Contains("Selected project: `Linked`", missing, StringComparison.Ordinal);
        Assert.DoesNotContain("disabled", missing, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Different_bindings_require_a_project_name_or_path(bool definition)
    {
        var (line, column) = _workspace.Position("Ping();");
        var ambiguous = await SearchAsync(definition, null, _workspace.SharedPath, line, column: column);
        Assert.Contains("Ambiguous", ambiguous, StringComparison.Ordinal);
        Assert.Contains("Pass `project`", ambiguous, StringComparison.Ordinal);
        Assert.Contains("App.csproj", ambiguous, StringComparison.Ordinal);
        Assert.Contains("Linked.csproj", ambiguous, StringComparison.Ordinal);
        Assert.Contains("Demo.First.Ping", ambiguous, StringComparison.Ordinal);
        Assert.Contains("Demo.Second.Ping", ambiguous, StringComparison.Ordinal);

        var app = await SearchAsync(definition, "Ping", _workspace.SharedPath, line, "App");
        Assert.Contains("Selected project: `App`", app, StringComparison.Ordinal);
        Assert.Contains(definition ? "Full name: Demo.First.Ping" : "(Projects: App)", app, StringComparison.Ordinal);

        var linked = await SearchAsync(definition, "Ping", _workspace.SharedPath, line, "Linked/Linked.csproj");
        Assert.Contains("Selected project: `Linked`", linked, StringComparison.Ordinal);
        Assert.Contains(definition ? "Full name: Demo.Second.Ping" : "(Projects: Linked)", linked, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Equivalent_declarations_accept_implicit_and_explicit_file_contexts(bool definition)
    {
        var (line, _) = _workspace.Position("Render(this");
        var result = await SearchAsync(definition, "Render", _workspace.SharedPath, line);
        Assert.Contains(definition ? "Full name: Demo.Commands.Render" : "Found 2 usages", result, StringComparison.Ordinal);

        var selected = await SearchAsync(definition, "Render", _workspace.SharedPath, project: "Linked");
        Assert.Contains("Selected project: `Linked`", selected, StringComparison.Ordinal);
        Assert.Contains(definition ? "Projects: Linked" : "Found 2 usages", selected, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Invalid_project_selectors_never_fall_back_to_the_first_project(bool definition)
    {
        var noFile = await SearchAsync(definition, "Render", null, project: "App");
        Assert.Contains("`project` requires `filePath`", noFile, StringComparison.Ordinal);

        var missing = await SearchAsync(definition, "Render", _workspace.SharedPath, project: "Link");
        Assert.Contains("was not found in the loaded workspace", missing, StringComparison.Ordinal);

        var wrongFile = Path.Combine(Path.GetDirectoryName(_workspace.SharedPath)!, "Broken.cs");
        var excluded = await SearchAsync(definition, "Run", wrongFile, project: "Linked");
        Assert.Contains("does not contain", excluded, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Identical_signatures_in_separate_files_are_distinct_bindings()
    {
        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        const string shared = "class Caller { void Run() => Target.Ping(); }";
        const string target = "class Target { public static void Ping() { } }";
        var path = Path.Combine(Path.GetTempPath(), "Shared.cs");
        foreach (var name in new[] { "First", "Second" })
        {
            var id = ProjectId.CreateNewId();
            solution = solution.AddProject(id, name, name, LanguageNames.CSharp)
                .AddMetadataReference(id, MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
                .AddDocument(DocumentId.CreateNewId(id), "Shared.cs", shared, filePath: path)
                .AddDocument(
                    DocumentId.CreateNewId(id),
                    "Target.cs",
                    target,
                    filePath: Path.Combine(Path.GetTempPath(), name, "Target.cs"));
        }

        var document = solution.GetDocument(solution.GetDocumentIdsWithFilePath(path).First())!;
        var (selection, error) = await FileSymbolSelection.ResolveAsync(
            document,
            null,
            null,
            "Ping",
            1,
            null,
            CancellationToken.None);
        Assert.Null(selection);
        Assert.NotNull(error);
        Assert.Contains("Ambiguous", error, StringComparison.Ordinal);
        Assert.Contains("`First`", error, StringComparison.Ordinal);
        Assert.Contains("`Second`", error, StringComparison.Ordinal);

        var firstTarget = document.Project.Documents.Single(file => file.Name == "Target.cs");
        var missingInFirst = solution.RemoveDocument(firstTarget.Id).GetDocument(document.Id)!;
        var (bound, bindingError) = await FileSymbolSelection.ResolveAsync(
            missingInFirst,
            null,
            null,
            "Ping",
            1,
            null,
            CancellationToken.None);
        Assert.Null(bindingError);
        Assert.NotNull(bound);
        Assert.NotEqual(document.Project.Id, bound.Document.Project.Id);
        Assert.Equal("Ping", bound.Symbol.Name);
    }

    private Task<string> SearchAsync(
        bool definition,
        string? name,
        string? path,
        int? line = null,
        string? project = null,
        int? column = null) =>
        definition
            ? _workspace.Tools.FindSymbolDefinition(name, path, line, column, project: project)
            : _workspace.Tools.FindSymbolReferences(name, path, line, column, project: project);

    private readonly ReferenceWorkspaceFixture _workspace;
}
