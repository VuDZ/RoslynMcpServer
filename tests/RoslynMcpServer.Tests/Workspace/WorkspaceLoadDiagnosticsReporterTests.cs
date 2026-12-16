using RoslynMcpServer.Diagnostics;
using Xunit;

namespace RoslynMcpServer.Tests.Workspace;

public sealed class WorkspaceLoadDiagnosticsReporterTests
{
    [Fact]
    public void Failure_keeps_blocking_examples_ahead_of_warning_flood_and_reports_incomplete_publication()
    {
        var warnings = Enumerable.Range(1, 2000)
            .Select(i => $"Warning (MSBuild design-time): XAML tag not found at line {i}.");
        var diagnostics = warnings.Concat([
            "Failure: Project file not found: 'A.vcxproj'",
            "Failure: Project file not found: 'B.vcxproj'",
        ]).ToArray();

        var report = WorkspaceLoadDiagnosticsReporter.FormatFailure("App.sln", 138, published: true, diagnostics);

        Assert.StartsWith("## Workspace loaded with errors (incomplete graph, semantic queries available)", report, StringComparison.Ordinal);
        Assert.Contains("**Projects opened:** 138", report, StringComparison.Ordinal);
        Assert.Contains("2 blocking, 2000 warnings", report, StringComparison.Ordinal);
        Assert.Contains("A.vcxproj", report, StringComparison.Ordinal);
        Assert.Contains("B.vcxproj", report, StringComparison.Ordinal);
        Assert.DoesNotContain("XAML tag", report, StringComparison.Ordinal);
        Assert.Contains("**Details omitted:** 0 blocking, 2000 warnings", report, StringComparison.Ordinal);
        Assert.Equal("status=failed", ToolLogAnalyzer.BuildSummaryLine(report));
        Assert.True(report.Length <= WorkspaceLoadDiagnosticsReporter.FailureReportLimit);
    }

    [Fact]
    public void Failure_reports_a_single_warning_in_both_counts()
    {
        var report = WorkspaceLoadDiagnosticsReporter.FormatFailure(
            "App.sln",
            1,
            published: true,
            ["Failure: Missing project", "Warning: Example"]);

        Assert.Contains("**Distinct diagnostics:** 1 blocking, 1 warning", report, StringComparison.Ordinal);
        Assert.Contains("**Details omitted:** 0 blocking, 1 warning.", report, StringComparison.Ordinal);
        Assert.DoesNotContain("1 warnings", report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void Failure_never_promises_semantic_queries_on_empty_or_unpublished_graphs(int projects, bool published)
    {
        var longText = new string('x', 20_000);
        var report = WorkspaceLoadDiagnosticsReporter.FormatFailure(
            "App.sln",
            projects,
            published,
            Enumerable.Range(0, 9).Select(i => $"Failure: {i} {longText}").ToArray(),
            $"## Workspace Load Failed (missing Compile target)\nRetry with targetFramework. {longText}");

        Assert.Contains("semantic workspace unavailable", report, StringComparison.Ordinal);
        Assert.Contains("9 blocking, 0 warnings", report, StringComparison.Ordinal);
        Assert.Contains("**Details omitted:** 5 blocking, 0 warnings", report, StringComparison.Ordinal);
        Assert.Contains("Retry with targetFramework.", report, StringComparison.Ordinal);
        Assert.EndsWith("[truncated]", report, StringComparison.Ordinal);
        Assert.True(report.Length <= WorkspaceLoadDiagnosticsReporter.FailureReportLimit);
    }

    [Fact]
    public void FormatSection_empty_returns_empty()
    {
        Assert.Equal(string.Empty, WorkspaceLoadDiagnosticsReporter.FormatSection([], briefOutput: true));
        Assert.Equal(string.Empty, WorkspaceLoadDiagnosticsReporter.FormatSection([], briefOutput: false));
    }

    [Fact]
    public void FormatBrief_groups_categories_and_codes()
    {
        var diagnostics = new[]
        {
            "Warning (MSBuild design-time): Msbuild failed when processing the file 'A.csproj' with message: warning MSB3270: architecture mismatch.",
            "Warning (MSBuild design-time): Msbuild failed when processing the file 'B.csproj' with message: warning MSB3270: architecture mismatch.",
            "Warning (MSBuild design-time): warning ASPDEPR007: IncludeOpenAPIAnalyzers is deprecated.",
            "Warning (NuGet compat): warning NU1701: Package 'X' was restored using .NETFramework.",
            "Warning (NuGet compat): warning NU1701: Package 'Y' was restored using .NETFramework.",
            "Warning (NuGet prune): PackageReference Foo will not be pruned.",
        };

        var brief = WorkspaceLoadDiagnosticsReporter.FormatBrief(diagnostics);

        Assert.StartsWith("Workspace diagnostics (brief): 6 warning(s).", brief, StringComparison.Ordinal);
        Assert.Contains("Categories: MSBuild design-time 3, NuGet compat 2, NuGet prune 1.", brief, StringComparison.Ordinal);
        Assert.Contains("Codes: MSB3270×2, NU1701×2, ASPDEPR007×1.", brief, StringComparison.Ordinal);
        Assert.Contains("Pass briefOutput=false for full messages.", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("Workspace diagnostics:", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("**Note:**", brief, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatBrief_single_warning_uses_singular()
    {
        var brief = WorkspaceLoadDiagnosticsReporter.FormatBrief(
            ["Warning (NuGet audit): Package 'Foo' 1.0.0 has a known vulnerability, https://github.com/advisories/GHSA-rxg9-xrhp-64gj"]);

        Assert.Contains("1 warning.", brief, StringComparison.Ordinal);
        Assert.Contains("Categories: NuGet audit 1.", brief, StringComparison.Ordinal);
        Assert.Contains("GHSA-rxg9-xrhp-64gj×1", brief, StringComparison.Ordinal);
        Assert.Contains("Pass briefOutput=false for full messages.", brief, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatBrief_unknown_kind_is_other_without_codes()
    {
        var brief = WorkspaceLoadDiagnosticsReporter.FormatBrief(
            ["Warning: some design-time advisory without an MSBuild code."]);

        Assert.Contains("Categories: other 1.", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("Codes:", brief, StringComparison.Ordinal);
        Assert.Contains("Pass briefOutput=false for full messages.", brief, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatBrief_caps_codes_at_max()
    {
        var diagnostics = Enumerable.Range(1, WorkspaceLoadDiagnosticsReporter.MaxBriefCodes + 2)
            .Select(i => $"Warning (MSBuild design-time): warning MSB{3000 + i}: item {i}.")
            .ToArray();

        var brief = WorkspaceLoadDiagnosticsReporter.FormatBrief(diagnostics);
        var codeSection = brief[(brief.IndexOf("Codes:", StringComparison.Ordinal) + "Codes:".Length)..];
        var codeSectionEnd = codeSection.IndexOf(". Pass", StringComparison.Ordinal);
        var listed = codeSection[..codeSectionEnd].Split(',', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(WorkspaceLoadDiagnosticsReporter.MaxBriefCodes, listed.Length);
        Assert.Contains("MSB3001×1", brief, StringComparison.Ordinal);
        Assert.DoesNotContain($"MSB{3000 + WorkspaceLoadDiagnosticsReporter.MaxBriefCodes + 2}×", brief, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatVerbose_lists_messages_and_notes()
    {
        var diagnostics = new[]
        {
            "Warning (MSBuild design-time): warning ASPDEPR007: IncludeOpenAPIAnalyzers is deprecated.",
            "Warning (NuGet compat): warning NU1701: Package 'X' was restored using .NETFramework.",
        };

        var verbose = WorkspaceLoadDiagnosticsReporter.FormatVerbose(diagnostics);

        Assert.StartsWith("Workspace diagnostics:", verbose, StringComparison.Ordinal);
        Assert.Contains("- Warning (MSBuild design-time):", verbose, StringComparison.Ordinal);
        Assert.Contains("- Warning (NuGet compat):", verbose, StringComparison.Ordinal);
        Assert.Contains("**Note:** Design-time MSBuild warnings", verbose, StringComparison.Ordinal);
        Assert.Contains("**Note:** NuGet TFM-compat advisories", verbose, StringComparison.Ordinal);
        Assert.DoesNotContain("briefOutput=false", verbose, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatSection_routes_brief_and_verbose()
    {
        var diagnostics = new[] { "Warning (NuGet prune): PackageReference Foo will not be pruned." };

        var brief = WorkspaceLoadDiagnosticsReporter.FormatSection(diagnostics, briefOutput: true);
        var verbose = WorkspaceLoadDiagnosticsReporter.FormatSection(diagnostics, briefOutput: false);

        Assert.Contains("Workspace diagnostics (brief):", brief, StringComparison.Ordinal);
        Assert.StartsWith("Workspace diagnostics:", verbose, StringComparison.Ordinal);
        Assert.Contains("**Note:** NuGet prune", verbose, StringComparison.Ordinal);
    }
}
