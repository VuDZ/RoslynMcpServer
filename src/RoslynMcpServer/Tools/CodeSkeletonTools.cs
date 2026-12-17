using System.ComponentModel;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RoslynMcpServer.Diagnostics;

namespace RoslynMcpServer.Tools;

public sealed class CodeSkeletonTools
{
    private const int DefaultPageSize = 20;
    public const int MaxDirectoryFiles = 100;

    private readonly ILogger<CodeSkeletonTools> _logger;

    public CodeSkeletonTools(ILogger<CodeSkeletonTools> logger)
    {
        _logger = logger;
    }

    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    public Task<string> GetCodeSkeleton(string? path, bool includeTests, CancellationToken cancellationToken) =>
        GetCodeSkeleton(path, includeTests, offset: 0, pageSize: DefaultPageSize, cancellationToken);

    [McpServerTool(Name = "get_code_skeleton", Title = "Get C# code skeleton from disk")]
    [Description(
        "Parses C# from disk (file or directory) and returns signatures with empty bodies. No workspace required. "
        + "For a loaded-workspace document use get_class_skeleton; for NuGet/DLLs use decompile tools.")]
    public async Task<string> GetCodeSkeleton(
        [Description("Path to a .cs file or a directory of .cs files.")]
        string? path = null,
        [Description("Include Test/Tests directories. Directory scans always skip bin/obj.")] bool includeTests = false,
        [Description("Directory file offset, zero-based.")] int offset = 0,
        [Description("Directory page size (1–100).")] int pageSize = DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(GetCodeSkeleton);

        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    "Error: `path` is required for `get_code_skeleton` (file or directory). "
                    + "For assembly-based inspection use `decompile_type` / `get_decompiled_class_skeleton` with `assemblyName` or `assemblyPath`.");
            }

            var fullPath = Path.GetFullPath(path.Trim());
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, $"Path not found: `{fullPath}`");
            }

            IReadOnlyList<string> targets;
            int? nextOffset = null;
            if (File.Exists(fullPath))
            {
                if (!string.Equals(Path.GetExtension(fullPath), ".cs", StringComparison.OrdinalIgnoreCase))
                {
                    return ToolTelemetry.TraceFailureAndReturn(toolName, $"File must have extension `.cs`: `{fullPath}`");
                }

                targets = [fullPath];
            }
            else
            {
                if (offset < 0)
                {
                    return ToolTelemetry.TraceFailureAndReturn(toolName, "Error: `offset` must be >= 0.");
                }

                if (pageSize is < 1 or > MaxDirectoryFiles)
                {
                    return ToolTelemetry.TraceFailureAndReturn(toolName, $"Error: `pageSize` must be between 1 and {MaxDirectoryFiles}.");
                }

                var files = CollectCsFilesFromDirectory(fullPath, includeTests, cancellationToken);
                if (files.Count == 0)
                {
                    var skipped = includeTests
                        ? "after skipping `bin`/`obj` segments"
                        : "after skipping `bin`/`obj`/`Test`/`Tests` segments. Use `includeTests=true` to include tests";
                    return ToolTelemetry.TraceAndReturn(toolName, $"No `.cs` files found under `{fullPath}` ({skipped}).");
                }

                if (offset >= files.Count)
                {
                    return ToolTelemetry.TraceAndReturn(toolName, $"No files at offset {offset}. Matched {files.Count} `.cs` files under `{fullPath}`.");
                }

                targets = files.GetRange(offset, Math.Min(pageSize, files.Count - offset));
                if (offset + targets.Count < files.Count)
                {
                    nextOffset = offset + targets.Count;
                }
            }

            var sb = new StringBuilder();
            foreach (var file in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("---");
                    sb.AppendLine();
                }

                await AppendFileSkeletonAsync(sb, file, cancellationToken).ConfigureAwait(false);
            }

            if (nextOffset.HasValue)
            {
                sb.AppendLine();
                sb.AppendLine($"Next offset: {nextOffset.Value}. Continue with `offset={nextOffset.Value}` and the same directory filters.");
            }

            return ToolTelemetry.TraceAndReturn(toolName, sb.ToString().TrimEnd());
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(toolName, "`get_code_skeleton` was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetCodeSkeleton failed for {Path}", path);
            return ToolTelemetry.TraceFailureAndReturn(toolName, $"Failed: {ex.Message}");
        }
    }

    private static async Task AppendFileSkeletonAsync(StringBuilder sb, string file, CancellationToken cancellationToken)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        var tree = CSharpSyntaxTree.ParseText(text, parseOptions, path: file, cancellationToken: cancellationToken);
        var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
        var rewritten = new SkeletonRewriter().Visit(root) ?? root;
        var formatted = rewritten.NormalizeWhitespace().ToFullString();

        sb.AppendLine($"## `{file}`");
        sb.AppendLine();
        sb.AppendLine("```csharp");
        sb.AppendLine(formatted.TrimEnd());
        sb.AppendLine("```");

        var diagnostics = tree.GetDiagnostics(cancellationToken)
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .Take(8)
            .ToList();
        if (diagnostics.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Parse/compiler notes (first few):");
            foreach (var diagnostic in diagnostics)
            {
                sb.AppendLine($"- [{diagnostic.Severity}] {diagnostic.Id}: {diagnostic.GetMessage()}");
            }
        }
    }

    private static List<string> CollectCsFilesFromDirectory(
        string rootDir,
        bool includeTests,
        CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        var discovered = new List<string>();
        foreach (var file in Directory.EnumerateFiles(rootDir, "*.cs", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ShouldSkipPathByDirectorySegments(file, includeTests))
            {
                continue;
            }

            discovered.Add(file);
        }

        discovered.Sort(static (left, right) =>
        {
            var order = StringComparer.OrdinalIgnoreCase.Compare(left, right);
            return order != 0 ? order : StringComparer.Ordinal.Compare(left, right);
        });
        return discovered;
    }

    private static bool ShouldSkipPathByDirectorySegments(string fullPath, bool includeTests)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(dir))
        {
            return false;
        }

        for (var current = dir; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current)!)
        {
            var segment = Path.GetFileName(current);
            if (segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || (!includeTests && (segment.Equals("Test", StringComparison.OrdinalIgnoreCase)
                    || segment.Equals("Tests", StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class SkeletonRewriter : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            var stripped = StripMethodOrLocalFunctionBody(node);
            return base.VisitMethodDeclaration(stripped);
        }

        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
        {
            var stripped = StripLocalFunctionBody(node);
            return base.VisitLocalFunctionStatement(stripped);
        }

        public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
        {
            var stripped = StripConstructorBody(node);
            return base.VisitConstructorDeclaration(stripped);
        }

        public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax node)
        {
            var stripped = StripProperty(node);
            return base.VisitPropertyDeclaration(stripped);
        }

        private static MethodDeclarationSyntax StripMethodOrLocalFunctionBody(MethodDeclarationSyntax node)
        {
            if (node.Modifiers.Any(SyntaxKind.AbstractKeyword) || node.Modifiers.Any(SyntaxKind.ExternKeyword))
            {
                return node;
            }

            if (node.Body is null && node.ExpressionBody is null)
            {
                return node;
            }

            var n = node;
            if (n.ExpressionBody is not null)
            {
                n = n.WithExpressionBody(null).WithSemicolonToken(default);
            }

            return n.WithBody(SyntaxFactory.Block());
        }

        private static LocalFunctionStatementSyntax StripLocalFunctionBody(LocalFunctionStatementSyntax node)
        {
            if (node.Body is null && node.ExpressionBody is null)
            {
                return node;
            }

            var n = node;
            if (n.ExpressionBody is not null)
            {
                n = n.WithExpressionBody(null).WithSemicolonToken(default);
            }

            return n.WithBody(SyntaxFactory.Block());
        }

        private static ConstructorDeclarationSyntax StripConstructorBody(ConstructorDeclarationSyntax node)
        {
            if (node.Body is null && node.ExpressionBody is null)
            {
                return node;
            }

            var n = node;
            if (n.ExpressionBody is not null)
            {
                n = n.WithExpressionBody(null).WithSemicolonToken(default);
            }

            return n.WithBody(SyntaxFactory.Block());
        }

        private static PropertyDeclarationSyntax StripProperty(PropertyDeclarationSyntax node)
        {
            var n = node;
            if (n.ExpressionBody is not null)
            {
                n = n.WithExpressionBody(null)
                    .WithSemicolonToken(default)
                    .WithInitializer(null)
                    .WithAccessorList(CreateSingleGetAccessorList());
                return n;
            }

            if (n.AccessorList is null)
            {
                return n;
            }

            if (!AccessorListHasImplementations(n.AccessorList))
            {
                return n;
            }

            var accessorList = n.AccessorList;
            n = n.WithInitializer(null);
            var newAccessors = SyntaxFactory.List(accessorList.Accessors.Select(ToStubAccessor));
            return n.WithAccessorList(SyntaxFactory.AccessorList(newAccessors));
        }

        private static bool AccessorListHasImplementations(AccessorListSyntax list)
        {
            foreach (var acc in list.Accessors)
            {
                if (acc.Body is not null || acc.ExpressionBody is not null)
                {
                    return true;
                }
            }

            return false;
        }

        private static AccessorDeclarationSyntax ToStubAccessor(AccessorDeclarationSyntax acc)
        {
            if (acc.Body is null && acc.ExpressionBody is null)
            {
                return acc;
            }

            // Event accessors must keep a body in strict C# — use an empty block.
            if (acc.IsKind(SyntaxKind.AddAccessorDeclaration) || acc.IsKind(SyntaxKind.RemoveAccessorDeclaration))
            {
                return acc.WithBody(SyntaxFactory.Block())
                    .WithExpressionBody(null)
                    .WithSemicolonToken(default(SyntaxToken));
            }

            return SyntaxFactory.AccessorDeclaration(acc.Kind())
                .WithAttributeLists(acc.AttributeLists)
                .WithModifiers(acc.Modifiers)
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
        }

        private static AccessorListSyntax CreateSingleGetAccessorList()
        {
            var getAccessor = SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration)
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
            return SyntaxFactory.AccessorList(SyntaxFactory.SingletonList(getAccessor));
        }
    }
}
