using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Tests.Testing;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Navigation;

public sealed class RenameSymbolTests
{
    [Fact]
    public async Task Default_preview_shows_an_unused_declaration_and_preserves_the_file()
    {
        await using var fixture = new BaselineLifecycleFixture();
        await File.WriteAllTextAsync(fixture.FirstPath, "class Widget {}", Encoding.Unicode);
        var original = await File.ReadAllBytesAsync(fixture.FirstPath);
        var tools = await LoadAsync(fixture);

        var preview = await tools.RenameSymbol(fixture.FirstPath, "Widget", "Panel");

        Assert.Contains("Scope: project", preview);
        Assert.Contains("Affected locations: 1 in 1 file", preview);
        Assert.Contains($"{fixture.FirstPath}:1:7 `Widget` -> `Panel`", preview);
        Assert.Equal(original, await File.ReadAllBytesAsync(fixture.FirstPath));

        var applied = await tools.RenameSymbol(fixture.FirstPath, "Widget", "Panel", previewOnly: false);

        Assert.Contains("Updated files: 1", applied);
        Assert.Equal("class Panel {}", await File.ReadAllTextAsync(fixture.FirstPath));
        Assert.True((await File.ReadAllBytesAsync(fixture.FirstPath)).AsSpan().StartsWith(Encoding.Unicode.Preamble));
    }

    [Theory]
    [InlineData("project", 2)]
    [InlineData("solution", 3)]
    public async Task Preview_and_apply_use_the_same_project_boundary(string scope, int expectedFiles)
    {
        await using var fixture = new BaselineLifecycleFixture();
        var library = fixture.OtherProject();
        var declaration = Path.Combine(Path.GetDirectoryName(library)!, "A.cs");
        var local = Path.Combine(Path.GetDirectoryName(library)!, "B.cs");
        const string Client = "class Client { Widget Value; }";
        await File.WriteAllTextAsync(declaration, "public class Widget {}");
        await File.WriteAllTextAsync(local, "class Local { Widget Value; }");
        await File.WriteAllTextAsync(fixture.FirstPath, Client);
        var project = XDocument.Load(fixture.ProjectPath);
        project.Root!.Add(new XElement("ItemGroup", new XElement("ProjectReference", new XAttribute("Include", library))));
        project.Save(fixture.ProjectPath);
        var tools = await LoadAsync(fixture);

        var preview = await tools.RenameSymbol(declaration, "Widget", "Panel", scope);

        Assert.Contains($"in {expectedFiles} file(s)", preview);
        Assert.Contains($"{declaration}:1:", preview);
        Assert.Contains($"{local}:1:", preview);
        Assert.Equal(scope == "solution", preview.Contains($"{fixture.FirstPath}:1:", StringComparison.Ordinal));
        Assert.Equal("public class Widget {}", await File.ReadAllTextAsync(declaration));
        Assert.Equal("class Local { Widget Value; }", await File.ReadAllTextAsync(local));
        Assert.Equal(Client, await File.ReadAllTextAsync(fixture.FirstPath));

        var applied = await tools.RenameSymbol(declaration, "Widget", "Panel", scope, previewOnly: false);

        Assert.Contains($"Updated files: {expectedFiles}", applied);
        Assert.Equal("public class Panel {}", await File.ReadAllTextAsync(declaration));
        Assert.Equal("class Local { Panel Value; }", await File.ReadAllTextAsync(local));
        Assert.Equal(scope == "solution" ? "class Client { Panel Value; }" : Client, await File.ReadAllTextAsync(fixture.FirstPath));
    }

    [Fact]
    public async Task Overloads_require_a_position_and_only_the_selected_overload_changes()
    {
        await using var fixture = new BaselineLifecycleFixture();
        const string Source = """
            class Widget
            {
                void Run() {}
                void Run(int x) {}
                void Invoke() { Run(); Run(1); }
            }
            """;
        await File.WriteAllTextAsync(fixture.FirstPath, Source);
        var tools = await LoadAsync(fixture);

        var ambiguous = await tools.RenameSymbol(fixture.FirstPath, "Run", "Execute", previewOnly: false);
        var preview = await tools.RenameSymbol(fixture.FirstPath, "Run", "Execute", line: 4, column: 10);

        Assert.Contains("Ambiguous", ambiguous);
        Assert.Contains("Affected locations: 2", preview);
        Assert.Contains($"{fixture.FirstPath}:4:10", preview);
        Assert.Contains($"{fixture.FirstPath}:5:", preview);
        Assert.DoesNotContain($"{fixture.FirstPath}:3:", preview);
        Assert.Equal(Source, await File.ReadAllTextAsync(fixture.FirstPath));

        var applied = await tools.RenameSymbol(fixture.FirstPath, "Run", "Execute", previewOnly: false, line: 4, column: 10);

        Assert.Contains("Updated files: 1", applied);
        var result = await File.ReadAllTextAsync(fixture.FirstPath);
        Assert.Contains("void Run() {}", result);
        Assert.Contains("void Execute(int x) {}", result);
        Assert.Contains("Run(); Execute(1);", result);
    }

    [Fact]
    public async Task Preview_reports_truncation_for_many_edits_and_long_names()
    {
        await using var fixture = new BaselineLifecycleFixture();
        var fields = Enumerable.Range(0, 120).Select(index => $"Widget Field{index};");
        var source = "class Widget {\n" + string.Join('\n', fields) + "\n}";
        await File.WriteAllTextAsync(fixture.FirstPath, source);
        var tools = await LoadAsync(fixture);

        var many = await tools.RenameSymbol(fixture.FirstPath, "Widget", "Panel");
        var large = await tools.RenameSymbol(fixture.FirstPath, "Widget", new string('X', 500));

        Assert.Contains("Affected locations: 121", many);
        Assert.Contains("truncated", many);
        Assert.True(many.Length <= 16_000);
        Assert.Contains("truncated", large);
        Assert.True(large.Length <= 16_000);
        Assert.Equal(source, await File.ReadAllTextAsync(fixture.FirstPath));
    }

    [Fact]
    public async Task Apply_reports_the_saved_file_and_keeps_an_external_edit_during_staging()
    {
        await using var fixture = new BaselineLifecycleFixture();
        await File.WriteAllTextAsync(fixture.FirstPath, "class Widget {}");
        await File.WriteAllTextAsync(fixture.SecondPath, "class Client { Widget Value; }");
        var tools = await LoadAsync(fixture);
        const string External = "class EditedElsewhere {}";
        fixture.Manager.AfterStagingPrefixForTests = path =>
        {
            if (path == fixture.SecondPath)
            {
                File.WriteAllText(path, External);
            }
        };

        var result = await tools.RenameSymbol(fixture.FirstPath, "Widget", "Panel", previewOnly: false);

        Assert.Contains("changed on disk", result);
        Assert.Contains(fixture.SecondPath, result);
        Assert.Contains("Saved paths (1)", result);
        Assert.Contains(fixture.FirstPath, result);
        Assert.Equal("class Panel {}", await File.ReadAllTextAsync(fixture.FirstPath));
        Assert.Equal(External, await File.ReadAllTextAsync(fixture.SecondPath));
        Assert.Empty(Directory.EnumerateFiles(fixture.Root, ".roslyn-mcp-write-*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_reports_partial_persistence_when_a_deleted_path_is_blocked_until_reload(bool recreate)
    {
        await using var fixture = new BaselineLifecycleFixture();
        const string Client = "class Client { Widget Value; }";
        const string Recreated = Client + " // restored";
        await File.WriteAllTextAsync(fixture.FirstPath, "class Widget {}");
        await File.WriteAllTextAsync(fixture.SecondPath, Client);
        var tools = await LoadAsync(fixture);
        var manager = fixture.Manager;
        await manager.Baseline.CaptureTask;
        var initial = await tools.RenameSymbol(fixture.FirstPath, "Widget", "Panel");
        Assert.Contains(fixture.SecondPath, initial);

        // Publish a new base in the same flush that blocks writes to the deleted document.
        File.Delete(fixture.SecondPath);
        manager.NotifyDiskWatcherChange(
            manager.DiskWatcherSession!,
            new FileSystemEventArgs(WatcherChangeTypes.Deleted, fixture.Root, Path.GetFileName(fixture.SecondPath)));
        await File.WriteAllTextAsync(fixture.FirstPath, "class Widget {} // edited");
        fixture.Deliver(fixture.FirstPath);
        await manager.GetPublishedSolutionAfterDiskSyncAsync();
        if (recreate)
        {
            await File.WriteAllTextAsync(fixture.SecondPath, Recreated);
            fixture.Deliver(fixture.SecondPath);
            await manager.GetPublishedSolutionAfterDiskSyncAsync();
        }

        var preview = await tools.RenameSymbol(fixture.FirstPath, "Widget", "Panel");
        Assert.Contains(fixture.SecondPath, preview);
        var result = await tools.RenameSymbol(fixture.FirstPath, "Widget", "Panel", previewOnly: false);

        Assert.DoesNotContain("Rename applied", result);
        Assert.Contains("Reload the workspace", result);
        Assert.Contains(fixture.SecondPath, result);
        Assert.Contains("Saved paths (1)", result);
        Assert.Contains(fixture.FirstPath, result);
        Assert.Equal("class Panel {} // edited", await File.ReadAllTextAsync(fixture.FirstPath));
        if (recreate)
        {
            Assert.Equal(Recreated, await File.ReadAllTextAsync(fixture.SecondPath));
        }
        else
        {
            Assert.False(File.Exists(fixture.SecondPath));
        }
    }

    private static async Task<UtilityTools> LoadAsync(BaselineLifecycleFixture fixture)
    {
        await fixture.LoadAsync();
        fixture.Manager.SilenceDiskWatchersForTests();
        return new UtilityTools(NullLogger<UtilityTools>.Instance, fixture.Manager);
    }
}
