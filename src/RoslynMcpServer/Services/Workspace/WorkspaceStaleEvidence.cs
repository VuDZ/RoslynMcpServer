namespace RoslynMcpServer.Services.Workspace;

/// <summary>
/// Retains one cause per kind of invalidation for one physical load. Watcher callbacks can race with
/// edits. Keep the first evidence without logging under the session gate or growing the symbol response.
/// See docs/field-feedback-2026-12/workspace.md (RF-011).
/// </summary>
internal sealed class WorkspaceStaleEvidence(Guid loadId)
{
    internal bool GraphChanged => Volatile.Read(ref _graph) is not null;

    internal bool MembershipChanged => Volatile.Read(ref _membership) is not null;

    internal void NoteGraphChange(string path, string eventKind) =>
        RecordFirst(ref _graph, path, eventKind);

    internal void NoteMembershipChange(string? path, string eventKind) =>
        RecordFirst(ref _membership, path, eventKind);

    internal string? Describe((string Path, WatcherChangeTypes Event)? pending)
    {
        var graph = Volatile.Read(ref _graph);
        var membership = Volatile.Read(ref _membership);
        if (graph is null && membership is null && pending is null)
        {
            return null;
        }

        var lines = new List<string> { $"### Stale workspace (load `{loadId}`)" };
        if (graph is not null)
        {
            lines.Add($"- Project graph: {graph}");
        }

        if (membership is not null)
        {
            lines.Add($"- Possible membership change: {membership}");
        }
        else if (pending is { } change)
        {
            lines.Add($"- Membership check pending: {change.Event} `{change.Path}`");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static void RecordFirst(ref Cause? target, string? path, string eventKind)
    {
        if (Volatile.Read(ref target) is null)
        {
            Interlocked.CompareExchange(ref target, new Cause(path, eventKind, DateTimeOffset.UtcNow), null);
        }
    }

    private sealed record Cause(string? Path, string EventKind, DateTimeOffset ObservedAt)
    {
        public override string ToString() => $"{EventKind} `{Path ?? "(path unknown)"}` at {ObservedAt:O}";
    }

    private Cause? _graph;
    private Cause? _membership;
}
