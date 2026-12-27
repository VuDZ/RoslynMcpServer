namespace RoslynMcpServer.Services.Workspace.Models;

/// <summary>Observations from a single workspace publication. No Roslyn objects or background tasks are retained.</summary>
internal sealed record WorkspaceIndexStatus(
    string Prewarm,
    TimeSpan? PrewarmElapsed,
    int PendingSourcePaths,
    int PendingOtherPaths,
    bool FullRefreshPending,
    string SourceCapture,
    string AssemblyRead,
    bool FullScanRequired,
    bool LoadGraphComplete,
    string? StaleDetails);
