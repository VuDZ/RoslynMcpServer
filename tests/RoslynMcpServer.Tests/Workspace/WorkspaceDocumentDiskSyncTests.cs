using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynMcpServer.Services;
using Xunit;

namespace RoslynMcpServer.Tests.Workspace;

public sealed class WorkspaceDocumentDiskSyncTests
{
    [Fact]
    public async Task ApplyAsync_updates_existing_document_from_disk()
    {
        using var ctx = TempProject.Create();
        File.WriteAllText(ctx.SourcePath, "class A { public int X; }");

        var result = await WorkspaceDocumentDiskSync.ApplyAsync(
            ctx.Workspace.CurrentSolution,
            new[] { ctx.SourcePath },
            refreshAllDocuments: false,
            StringComparison.OrdinalIgnoreCase);

        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Added);
        var text = await result.Solution.GetDocument(ctx.DocumentId)!.GetTextAsync();
        Assert.Contains("public int X", text.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyAsync_refreshes_identity_when_text_is_unchanged()
    {
        using var ctx = TempProject.Create();

        var result = await WorkspaceDocumentDiskSync.ApplyAsync(
            ctx.Workspace.CurrentSolution,
            new[] { ctx.SourcePath },
            refreshAllDocuments: false,
            StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, result.Updated);
        Assert.Equal(1, result.Unchanged);
        var text = await result.Solution.GetDocument(ctx.DocumentId)!.GetTextAsync();
        Assert.Contains("class A", text.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyAsync_does_not_add_new_cs_under_project_directory()
    {
        using var ctx = TempProject.Create();
        var extra = Path.Combine(ctx.Root, "B.cs");
        File.WriteAllText(extra, "class B {}");
        var beforeCount = ctx.Workspace.CurrentSolution.Projects.SelectMany(p => p.Documents).Count();

        var result = await WorkspaceDocumentDiskSync.ApplyAsync(
            ctx.Workspace.CurrentSolution,
            new[] { extra },
            refreshAllDocuments: false,
            StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, result.Added);
        Assert.Contains(result.Unrepresentable, p => string.Equals(p, extra, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(beforeCount, result.Solution.Projects.SelectMany(p => p.Documents).Count());
        Assert.DoesNotContain(
            result.Solution.Projects.SelectMany(p => p.Documents),
            d => string.Equals(d.FilePath, extra, StringComparison.OrdinalIgnoreCase));
        Assert.True(ReferenceEquals(ctx.Workspace.CurrentSolution, result.Solution));
    }

    [Fact]
    public async Task ApplyAsync_does_not_remove_document_when_file_deleted()
    {
        using var ctx = TempProject.Create();
        var loaded = ctx.Workspace.CurrentSolution.GetDocument(ctx.DocumentId)!;
        _ = await loaded.GetTextAsync();
        Assert.True(loaded.TryGetText(out _));
        File.Delete(ctx.SourcePath);

        var result = await WorkspaceDocumentDiskSync.ApplyAsync(
            ctx.Workspace.CurrentSolution,
            new[] { ctx.SourcePath },
            refreshAllDocuments: false,
            StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, result.Removed);
        Assert.NotNull(result.Solution.GetDocument(ctx.DocumentId));
        Assert.Contains(
            result.Unrepresentable,
            p => string.Equals(p, ctx.SourcePath, StringComparison.OrdinalIgnoreCase));
        Assert.True(ReferenceEquals(ctx.Workspace.CurrentSolution, result.Solution));
    }

    [Fact]
    public async Task ApplyAsync_updates_known_file_and_reports_new_file_unrepresentable()
    {
        using var ctx = TempProject.Create();
        File.WriteAllText(ctx.SourcePath, "class A { public int X; }");
        var extra = Path.Combine(ctx.Root, "B.cs");
        File.WriteAllText(extra, "class B {}");

        var result = await WorkspaceDocumentDiskSync.ApplyAsync(
            ctx.Workspace.CurrentSolution,
            new[] { ctx.SourcePath, extra },
            refreshAllDocuments: false,
            StringComparison.OrdinalIgnoreCase);

        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.Single(result.Unrepresentable);
        Assert.Contains(result.Unrepresentable, p => string.Equals(p, extra, StringComparison.OrdinalIgnoreCase));
        var text = await result.Solution.GetDocument(ctx.DocumentId)!.GetTextAsync();
        Assert.Contains("public int X", text.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            result.Solution.Projects.SelectMany(p => p.Documents),
            d => string.Equals(d.FilePath, extra, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ApplyAsync_ignores_bin_paths()
    {
        using var ctx = TempProject.Create();
        var binDir = Path.Combine(ctx.Root, "bin", "Debug");
        Directory.CreateDirectory(binDir);
        var binCs = Path.Combine(binDir, "Generated.cs");
        File.WriteAllText(binCs, "class Generated {}");

        var result = await WorkspaceDocumentDiskSync.ApplyAsync(
            ctx.Workspace.CurrentSolution,
            new[] { binCs },
            refreshAllDocuments: false,
            StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, result.Added);
        Assert.DoesNotContain(
            result.Solution.Projects.SelectMany(p => p.Documents),
            d => string.Equals(d.FilePath, binCs, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Path_lookup_preserves_document_order_and_is_scoped_to_the_snapshot_and_comparison()
    {
        using var ctx = TempProject.Create();
        var other = ProjectId.CreateNewId();
        var alias = DocumentId.CreateNewId(ctx.DocumentId.ProjectId);
        var linked = DocumentId.CreateNewId(other);
        var upper = DocumentId.CreateNewId(other);
        var spelling = Path.Combine(ctx.Root, "sub", "..", "A.cs");
        var otherCase = Path.Combine(ctx.Root, "A.CS");
        var missing = Path.Combine(ctx.Root, "Missing.cs");
        var text = SourceText.From("class A {}");
        var solution = ctx.Workspace.CurrentSolution
            .AddProject(other, "Other", "Other", LanguageNames.CSharp)
            .AddDocument(linked, "Linked.cs", text, filePath: ctx.SourcePath)
            .AddDocument(alias, "Alias.cs", text, filePath: spelling)
            .AddDocument(upper, "OtherCase.cs", text, filePath: otherCase)
            .AddAdditionalDocument(DocumentId.CreateNewId(other), "A.cs", text, filePath: ctx.SourcePath);

        var exact = WorkspaceDocumentPaths.Sources(solution, StringComparison.Ordinal);
        Assert.DoesNotContain(alias, solution.GetDocumentIdsWithFilePath(ctx.SourcePath));
        Assert.Equal(new[] { ctx.DocumentId, alias, linked }, exact[ctx.SourcePath]);
        Assert.Equal(upper, Assert.Single(exact[otherCase]));
        Assert.Empty(exact[missing]);
        Assert.Same(exact, WorkspaceDocumentPaths.Sources(solution, StringComparison.Ordinal));

        var insensitive = WorkspaceDocumentPaths.Sources(solution, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { ctx.DocumentId, alias, linked, upper }, insensitive[otherCase]);

        var moved = solution.WithDocumentFilePath(ctx.DocumentId, missing);
        var changed = WorkspaceDocumentPaths.Sources(moved, StringComparison.Ordinal);
        Assert.Equal(ctx.DocumentId, Assert.Single(changed[missing]));
        Assert.Equal(new[] { alias, linked }, changed[ctx.SourcePath]);
        Assert.Empty(exact[missing]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_disk_batch_updates_all_known_paths_and_reports_unknown_paths(bool refreshAll)
    {
        using var ctx = TempProject.Create();
        var second = DocumentId.CreateNewId(ctx.DocumentId.ProjectId);
        var secondPath = Path.Combine(ctx.Root, "Second.cs");
        var unknown = Path.Combine(ctx.Root, "Unknown.cs");
        var solution = ctx.Workspace.CurrentSolution
            .AddDocument(second, "Second.cs", SourceText.From("class Old {}"), filePath: Path.Combine(ctx.Root, ".", "Second.cs"));
        await File.WriteAllTextAsync(ctx.SourcePath, "class First {}");
        await File.WriteAllTextAsync(secondPath, "class Second {}");
        await File.WriteAllTextAsync(unknown, "class Unknown {}");
        string[] dirty = refreshAll ? [unknown] : [ctx.SourcePath, secondPath, unknown];

        var result = await WorkspaceDocumentDiskSync.ApplyAsync(solution, dirty, refreshAll, StringComparison.Ordinal);

        Assert.Equal(2, result.Updated);
        Assert.Equal(unknown, Assert.Single(result.Unrepresentable));
        Assert.Equal("class First {}", (await result.Solution.GetDocument(ctx.DocumentId)!.GetTextAsync()).ToString());
        Assert.Equal("class Second {}", (await result.Solution.GetDocument(second)!.GetTextAsync()).ToString());
    }

    [Fact]
    public async Task A_batch_matches_normalized_additional_and_config_paths_separately_from_source_files()
    {
        using var ctx = TempProject.Create();
        var payload = ctx.SourcePath;
        var config = Path.Combine(ctx.Root, ".editorconfig");
        const string ConfigText = "root = true";
        await File.WriteAllTextAsync(payload, "new additional text");
        await File.WriteAllTextAsync(config, ConfigText);
        var additional = DocumentId.CreateNewId(ctx.DocumentId.ProjectId);
        var solution = ctx.Workspace.CurrentSolution.AddAdditionalDocument(
            additional,
            "A.cs",
            SourceText.From("old"),
            filePath: Path.Combine(ctx.Root, ".", "A.cs"));
        var analyzerConfig = solution.GetProject(ctx.DocumentId.ProjectId)!
            .AddAnalyzerConfigDocument(".editorconfig", SourceText.From(""), filePath: Path.Combine(ctx.Root, ".", ".editorconfig"));
        solution = analyzerConfig.Project.Solution;

        var index = WorkspaceDocumentPaths.AdditionalAndConfig(solution, StringComparison.Ordinal);
        Assert.Equal(additional, Assert.Single(index[payload]));
        Assert.Equal(analyzerConfig.Id, Assert.Single(index[config]));
        Assert.Equal(ctx.DocumentId, Assert.Single(WorkspaceDocumentPaths.Sources(solution, StringComparison.Ordinal)[payload]));
        var updates = await WorkspaceNonCSharpDiskSync.ReadUpdatesAsync(
            solution,
            [payload, config],
            StringComparison.Ordinal,
            CancellationToken.None);
        Assert.Equal(2, updates.Count);

        var applied = WorkspaceNonCSharpDiskSync.Apply(solution, updates.ToDictionary(), StringComparison.Ordinal);
        Assert.Equal("new additional text", (await applied.GetAdditionalDocument(additional)!.GetTextAsync()).ToString());
        Assert.Equal(ConfigText, (await applied.GetAnalyzerConfigDocument(analyzerConfig.Id)!.GetTextAsync()).ToString());
        Assert.Equal("class A {}", (await applied.GetDocument(ctx.DocumentId)!.GetTextAsync()).ToString());
        Assert.Same(index, WorkspaceDocumentPaths.AdditionalAndConfig(solution, StringComparison.Ordinal));
    }

    private sealed class TempProject : IDisposable
    {
        private TempProject(AdhocWorkspace workspace, string root, string sourcePath, DocumentId documentId)
        {
            Workspace = workspace;
            Root = root;
            SourcePath = sourcePath;
            DocumentId = documentId;
        }

        public AdhocWorkspace Workspace { get; }
        public string Root { get; }
        public string SourcePath { get; }
        public DocumentId DocumentId { get; }

        public static TempProject Create()
        {
            var root = Path.Combine(Path.GetTempPath(), "RoslynMcpDiskSync_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var csproj = Path.Combine(root, "P.csproj");
            var source = Path.Combine(root, "A.cs");
            File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            File.WriteAllText(source, "class A {}");

            var workspace = new AdhocWorkspace();
            var projectInfo = ProjectInfo.Create(
                ProjectId.CreateNewId(),
                VersionStamp.Create(),
                "P",
                "P",
                LanguageNames.CSharp,
                filePath: csproj);
            var project = workspace.AddProject(projectInfo);
            var document = project.AddDocument("A.cs", SourceText.From("class A {}"), filePath: source);
            if (!workspace.TryApplyChanges(document.Project.Solution))
            {
                throw new InvalidOperationException("TryApplyChanges failed for test workspace.");
            }

            var applied = workspace.CurrentSolution.GetDocument(document.Id)
                ?? throw new InvalidOperationException("Document missing after apply.");
            return new TempProject(workspace, root, source, applied.Id);
        }

        public void Dispose()
        {
            Workspace.Dispose();
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
