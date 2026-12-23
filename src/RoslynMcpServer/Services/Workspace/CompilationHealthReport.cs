using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace RoslynMcpServer.Services.Workspace;

internal static class CompilationHealthReport
{
    /// <summary>Reads the selected project from the synchronized, sanitized solution.</summary>
    internal static async Task<string> ForProjectAsync(Project project, CancellationToken cancellationToken)
    {
        var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        return Format(compilation, cancellationToken);
    }

    internal static string Format(Compilation? compilation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (compilation is null)
        {
            return "Compilation health unavailable. Roslyn returned no compilation for this project.";
        }

        var groups = GroupDiagnostics(compilation, cancellationToken);
        var errors = groups.Where(g => g.Key.Severity == DiagnosticSeverity.Error).Sum(g => g.Value.Count);
        var warnings = groups.Where(g => g.Key.Severity == DiagnosticSeverity.Warning).Sum(g => g.Value.Count);
        var sb = new StringBuilder();
        sb.AppendLine("Compilation health (loaded Roslyn snapshot, compiler diagnostics only)");
        sb.AppendLine($"Errors: {errors}. Warnings: {warnings}.");
        var predefined = groups.Where(g => g.Key.Id == "CS0518").Sum(g => g.Value.Count);
        var unresolved = groups.Where(g => IsReferenceDiagnostic(g.Key.Id)).Sum(g => g.Value.Count);
        sb.AppendLine($"Missing predefined type diagnostics: {predefined}.");
        sb.AppendLine($"Unresolved type or reference diagnostics: {unresolved}.");
        foreach (var type in MissingCoreTypes(compilation))
        {
            sb.AppendLine($"Missing core type: {type}.");
        }

        if (predefined > 0 || unresolved > 0)
        {
            sb.AppendLine("Check the selected target framework and loaded references with `includeMetadataReferences=true`.");
        }

        const int MaxGroups = 12;
        var ordered = groups.OrderByDescending(g => g.Key.Id == "CS0518" || IsReferenceDiagnostic(g.Key.Id))
            .ThenByDescending(g => g.Key.Severity)
            .ThenByDescending(g => g.Value.Count)
            .ThenBy(g => g.Key.Id, StringComparer.Ordinal);
        foreach (var (key, group) in ordered.Take(MaxGroups))
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.AppendLine($"- {key.Severity} {key.Id} ({group.Count}): {FormatExample(group.Example)}");
        }

        if (groups.Count > MaxGroups)
        {
            sb.AppendLine($"Omitted {groups.Count - MaxGroups} more diagnostic groups. Totals include all groups.");
        }

        return sb.ToString().TrimEnd();
    }

    internal static IReadOnlyList<string> MissingCoreTypes(Compilation compilation)
    {
        // A single CS0518 example can hide other missing types, including Boolean at a call site.
        // See docs/field-feedback-2026-12/verification-175/field-findings.md.
        ReadOnlySpan<SpecialType> types =
        [
            SpecialType.System_Object,
            SpecialType.System_Boolean,
            SpecialType.System_Int32,
            SpecialType.System_String,
            SpecialType.System_Void
        ];
        var missing = new List<string>();
        foreach (var type in types)
        {
            if (compilation.GetSpecialType(type).TypeKind == TypeKind.Error)
            {
                missing.Add(type.ToString().Replace('_', '.'));
            }
        }

        return missing;
    }

    private static Dictionary<(string Id, DiagnosticSeverity Severity), (int Count, Diagnostic Example)> GroupDiagnostics(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        // File diagnostics miss project-wide failures such as an absent metadata file (CS0006).
        var diagnostics = compilation.GetDiagnostics(cancellationToken);
        var groups = new Dictionary<(string Id, DiagnosticSeverity Severity), (int Count, Diagnostic Example)>();
        foreach (var diagnostic in diagnostics)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (diagnostic.IsSuppressed || diagnostic.Severity is not (DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
            {
                continue;
            }

            var key = (diagnostic.Id, diagnostic.Severity);
            groups[key] = groups.TryGetValue(key, out var group)
                ? (group.Count + 1, group.Example)
                : (1, diagnostic);
        }

        return groups;
    }

    private static bool IsReferenceDiagnostic(string id) =>
        id is "CS0006" or "CS0009" or "CS0012" or "CS0234" or "CS0246" or "CS0400"
            or "CS1068" or "CS1069" or "CS1070" or "CS1705" or "CS7068" or "CS7069";

    private static string FormatExample(Diagnostic diagnostic)
    {
        const int MaxLength = 320;
        var location = "(no source location)";
        if (diagnostic.Location.IsInSource)
        {
            var span = diagnostic.Location.GetLineSpan();
            // Keep the filename and leave room for the coordinates and compiler message even in deep trees.
            const int MaxPathLength = MaxLength / 2;
            var path = span.Path;
            if (path.Length > MaxPathLength)
            {
                var start = path.Length - MaxPathLength + 1;
                path = "…" + path[(char.IsLowSurrogate(path[start]) ? start + 1 : start)..];
            }

            location = $"{path}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1})";
        }

        var example = $"{location}: {diagnostic.GetMessage(CultureInfo.InvariantCulture)}".ReplaceLineEndings(" ");
        if (example.Length <= MaxLength)
        {
            return example;
        }

        var end = char.IsHighSurrogate(example[MaxLength - 2]) ? MaxLength - 2 : MaxLength - 1;
        return example[..end] + "…";
    }
}
