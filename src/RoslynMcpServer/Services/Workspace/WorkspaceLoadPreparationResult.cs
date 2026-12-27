using Microsoft.CodeAnalysis;
using RoslynMcpServer.Services.Workspace.Models;

namespace RoslynMcpServer.Services.Workspace;

/// <summary>
/// The graph and response metadata captured together before another load can replace the active session.
/// </summary>
internal sealed record WorkspaceLoadPreparationResult(
    Solution Solution,
    IReadOnlyList<AnalyzerReferenceShadowCopier.RewriteResult> ShadowCopyResults,
    ProjectListSnapshot PublishedProjectList,
    IReadOnlyList<WorkspaceDiagnostic> Diagnostics,
    string? Configuration,
    string? Platform,
    string? TargetFramework,
    string? BuildArgs,
    string? SemanticUnavailableMessage,
    AnalyzerShadowPublicationPlan? PublicationPlan,
    AnalyzerExecutionObservation ExecutionObservation,
    bool ShadowCopyAnalyzersEnabled,
    string? ProjectGraphStaleHint,
    bool CacheHit);
