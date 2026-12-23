using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using RoslynMcpServer.Services.Workspace;

namespace RoslynMcpServer.Services.Build;

/// <summary>Solution settings that a direct project invocation would otherwise lose.</summary>
internal sealed record TestProjectSettings(string SolutionDirectory, string? Configuration, string? Platform)
{
    internal static TestProjectSettings? TryResolve(
        string? solutionPath,
        string projectPath,
        string? configuration,
        string? platform)
    {
        if (WorkspaceInputPath.Classify(projectPath) != WorkspaceInputKind.CSharpProject
            || string.IsNullOrEmpty(solutionPath)
            || !WorkspaceInputPath.IsSolution(WorkspaceInputPath.Classify(solutionPath)))
        {
            return null;
        }

        try
        {
            var solution = SolutionFile.Parse(solutionPath);
            var fullPath = Path.GetFullPath(projectPath);
            var project = solution.ProjectsInOrder.FirstOrDefault(entry =>
                entry.ProjectType != SolutionProjectType.SolutionFolder
                && InputPathCanon.Comparer.Equals(InputPathCanon.TryCanonicalize(entry.AbsolutePath), fullPath));
            if (project is null)
            {
                return null;
            }

            // A solution's Debug|Win32 can select Debug|x86 for a managed project.
            var pair = $"{configuration ?? solution.GetDefaultConfigurationName()}|{platform ?? solution.GetDefaultPlatformName()}";
            project.ProjectConfigurations.TryGetValue(pair, out var mapping);
            var directory = Path.GetDirectoryName(solutionPath)!.Replace(Path.DirectorySeparatorChar, '/');
            return new TestProjectSettings(
                directory.EndsWith('/') ? directory : directory + "/",
                mapping?.ConfigurationName,
                mapping?.PlatformName);
        }
        catch (Exception ex) when (ex is InvalidProjectFileException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // A moved or unreadable solution must not prevent a standalone project run.
            return null;
        }
    }

    internal DotNetTestArguments.CliPlan ApplySolutionDirectory(DotNetTestArguments.CliPlan plan)
    {
        // Even --no-build evaluates project imports. Use a final slash so the Windows
        // command line parser cannot consume the closing quote as an escaped quote.
        var value = ProjectCollection.Escape(SolutionDirectory)
            .Replace(",", "%2C", StringComparison.Ordinal)
            .Replace("\"", "%22", StringComparison.Ordinal);
        var argument = $" -p:SolutionDir=\"{value}\"";
        return plan with
        {
            PreTestBuildArguments = plan.PreTestBuildArguments is { } build ? build + argument : null,
            TestArguments = plan.TestArguments + argument,
        };
    }
}
