using System.ComponentModel;
using System.Text;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.TypeSystem;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Services;
using DecompilerAccessibility = ICSharpCode.Decompiler.TypeSystem.Accessibility;
using DecompilerTypeKind = ICSharpCode.Decompiler.TypeSystem.TypeKind;

namespace RoslynMcpServer.Tools;

public sealed class CodeAnalysisTools
{
    private readonly SolutionManager _solutionManager;
    private readonly ILogger<CodeAnalysisTools> _logger;

    public CodeAnalysisTools(SolutionManager solutionManager, ILogger<CodeAnalysisTools> logger)
    {
        _solutionManager = solutionManager;
        _logger = logger;
    }

    [McpServerTool(Name = "get_class_skeleton", Title = "Get C# class skeleton")]
    [Description(
        "Returns type and member signatures for a .cs file in the loaded workspace. Requires load_workspace. "
        + "For raw disk use get_code_skeleton; for NuGet/DLLs use get_decompiled_class_skeleton.")]
    public async Task<string> GetClassSkeleton(
        [Description("Path to a .cs file in the loaded workspace.")]
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath);
            var document = await _solutionManager.FindDocumentAsync(fullPath, cancellationToken);
        if (document is null)
        {
            if (_solutionManager.PublicationAdmission == SemanticPublicationAdmission.Unavailable)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(GetClassSkeleton),
                    _solutionManager.FormatNoPublishedSolutionMessage(
                        $"The file was not found in the published semantic workspace: `{fullPath}`."));
            }

            return ToolTelemetry.TraceFailureAndReturn(
                nameof(GetClassSkeleton),
                $"The file was not found in the workspace: `{fullPath}`. Load the solution or load_workspace first, or verify the path.");
        }

        var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken);
        if (semanticModel is null || syntaxRoot is null)
        {
            return ToolTelemetry.TraceFailureAndReturn(
                nameof(GetClassSkeleton),
                $"Could not obtain semantic model or syntax tree for file: `{fullPath}`.");
        }

        var walker = new ClassSkeletonWalker();
        walker.Visit(syntaxRoot);

        var skeleton = walker.GetText();
        if (string.IsNullOrWhiteSpace(skeleton))
        {
            skeleton = "// No namespace or type declarations found.";
        }

        return ToolTelemetry.TraceAndReturn(
            nameof(GetClassSkeleton),
            $"```csharp{Environment.NewLine}{skeleton}{Environment.NewLine}```");
    }

    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    public Task<string> GetDiagnosticsForFile(string filePath, CancellationToken cancellationToken) =>
        GetDiagnosticsForFile(filePath, line: null, project: null, cancellationToken);

    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    public Task<string> GetDiagnosticsForFile(string filePath, int? line, CancellationToken cancellationToken) =>
        GetDiagnosticsForFile(filePath, line, project: null, cancellationToken);

    [McpServerTool(Name = "get_diagnostics_for_file", Title = "Get diagnostics for file")]
    [Description("File warnings and errors per project. Requires load_workspace.")]
    public async Task<string> GetDiagnosticsForFile(
        [Description("Workspace .cs file.")] string filePath,
        [Description("1-based. Adds line activity and preprocessor symbols.")] int? line = null,
        [Description("Exact project name or project file path. Default all containing projects.")] string? project = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetDiagnosticsForFile), "Error: `filePath` is empty.");
            }

            if (line is < 1)
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetDiagnosticsForFile), $"Line must be >= 1 (got {line}).");
            }

            var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath);
            if (!string.Equals(Path.GetExtension(fullPath), ".cs", StringComparison.OrdinalIgnoreCase))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetDiagnosticsForFile), $"Path must point to a .cs file: `{fullPath}`.");
            }

            var document = await _solutionManager.FindDocumentAsync(fullPath, cancellationToken);
            if (document is null)
            {
                if (_solutionManager.PublicationAdmission == SemanticPublicationAdmission.Unavailable)
                {
                    return ToolTelemetry.TraceFailureAndReturn(
                        nameof(GetDiagnosticsForFile),
                        _solutionManager.FormatNoPublishedSolutionMessage(
                            $"Document was not found in the published semantic workspace: `{fullPath}`."));
                }

                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(GetDiagnosticsForFile),
                    $"Document was not found in the active workspace: `{fullPath}`.");
            }

            var (documents, selectionError) = LinkedDocumentSelector.Select(
                document,
                project,
                _solutionManager.GetLoadedWorkspacePath());
            if (selectionError is not null)
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetDiagnosticsForFile), selectionError);
            }

            var report = new StringBuilder();
            if (line is int lineNumber)
            {
                var error = await AppendCompilationContextAsync(report, documents, lineNumber, cancellationToken);
                if (error is not null)
                {
                    return ToolTelemetry.TraceFailureAndReturn(nameof(GetDiagnosticsForFile), error);
                }
            }

            foreach (var file in documents)
            {
                var model = await file.GetSemanticModelAsync(cancellationToken);
                if (model is null)
                {
                    return ToolTelemetry.TraceFailureAndReturn(
                        nameof(GetDiagnosticsForFile),
                        $"Could not obtain semantic model for `{fullPath}` in `{ProjectLabel(file)}`.");
                }

                if (file != documents[0])
                {
                    report.AppendLine();
                }

                if (documents.Length > 1 || line is not null || project is not null)
                {
                    report.AppendLine($"Whole-file diagnostics for project `{ProjectLabel(file)}`:");
                }

                AppendDiagnostics(report, model, fullPath, cancellationToken);
            }

            return ToolTelemetry.TraceAndReturn(nameof(GetDiagnosticsForFile), report.ToString());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetDiagnosticsForFile failed for {FilePath}", filePath);
            return ToolTelemetry.TraceFailureAndReturn(nameof(GetDiagnosticsForFile), $"Failed to get diagnostics: {ex.Message}");
        }
    }

    [McpServerTool(Name = "explore_assembly", Title = "Explore referenced assembly")]
    [Description(
        "Lists public types in an external assembly via ILSpy. Pass assemblyName (requires load_workspace) or assemblyPath.")]
    public Task<string> ExploreAssembly(
        [Description("Assembly simple name without .dll.")] string? assemblyName = null,
        [Description("Absolute path to a .dll. Bypasses workspace resolve.")] string? assemblyPath = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var solution = _solutionManager.GetCurrentSolution();
            var resolved = AssemblyReferenceResolver.Resolve(solution, assemblyName, assemblyPath);
            if (!resolved.Success)
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ExploreAssembly), resolved.ErrorMessage!));
            }

            var dllPath = resolved.DllPath!;
            cancellationToken.ThrowIfCancellationRequested();
            var session = DecompilerHost.Create(dllPath);
            var decompiler = session.Decompiler;

            var visibleTopLevelTypes = decompiler.TypeSystem.MainModule.TopLevelTypeDefinitions
                .Where(static typeDef => IsVisibleClassOrInterface(typeDef))
                .OrderBy(typeDef => typeDef.Namespace, StringComparer.Ordinal)
                .ThenBy(typeDef => typeDef.Name, StringComparer.Ordinal)
                .ToList();

            if (visibleTopLevelTypes.Count == 0)
            {
                return Task.FromResult(
                    ToolTelemetry.TraceAndReturn(
                        nameof(ExploreAssembly),
                        $"Assembly `{Path.GetFileName(dllPath)}` was found, but no public/protected top-level classes or interfaces were discovered."));
            }

            var byNamespace = visibleTopLevelTypes
                .GroupBy(typeDef => string.IsNullOrWhiteSpace(typeDef.Namespace) ? "(global namespace)" : typeDef.Namespace)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .ToList();

            var sb = new StringBuilder();
            sb.AppendLine($"Assembly: `{Path.GetFileName(dllPath)}`");
            sb.AppendLine($"Path: `{dllPath}`");
            sb.AppendLine($"Namespaces: {byNamespace.Count}, Types: {visibleTopLevelTypes.Count}");
            sb.AppendLine();

            foreach (var group in byNamespace)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sb.AppendLine($"## {group.Key}");
                foreach (var typeDef in group)
                {
                    var kind = typeDef.Kind == DecompilerTypeKind.Interface ? "interface" : "class";
                    sb.AppendLine($"- {kind} {typeDef.Name}");
                }

                sb.AppendLine();
            }

            return Task.FromResult(
                ToolTelemetry.TraceAndReturn(
                    nameof(ExploreAssembly),
                    AppendUnresolvedReferencesNote(sb.ToString().TrimEnd(), session)));
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ExploreAssembly), "ExploreAssembly was cancelled."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ExploreAssembly failed for {AssemblyName} {AssemblyPath}", assemblyName, assemblyPath);
            return Task.FromResult(
                ToolTelemetry.TraceFailureAndReturn(
                    nameof(ExploreAssembly),
                    FormatDecompilerToolError(assemblyName, assemblyPath, "Failed to explore assembly", ex)));
        }
    }

    [McpServerTool(Name = "decompile_type", Title = "Decompile referenced type")]
    [Description(
        "Decompiles a type from an external assembly. For large types use get_decompiled_class_skeleton or get_decompiled_method_body. "
        + "load_workspace is required when using assemblyName only.")]
    public Task<string> DecompileType(
        [Description("Assembly simple name without .dll. Omit when assemblyPath is set.")] string? assemblyName = null,
        [Description("Absolute path to a .dll. Bypasses workspace resolve.")] string? assemblyPath = null,
        [Description("Full type name with namespace.")] string fullTypeName = "",
        CancellationToken cancellationToken = default)
    {
        try
        {
            const int maxAllowedLines = 500;

            if (string.IsNullOrWhiteSpace(fullTypeName))
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(DecompileType), "Error: `fullTypeName` is empty."));
            }

            var solution = _solutionManager.GetCurrentSolution();
            var resolved = AssemblyReferenceResolver.Resolve(solution, assemblyName, assemblyPath);
            if (!resolved.Success)
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(DecompileType), resolved.ErrorMessage!));
            }

            var dllPath = resolved.DllPath!;
            cancellationToken.ThrowIfCancellationRequested();
            var session = DecompilerHost.Create(dllPath);
            var decompiler = session.Decompiler;
            var typeInfo = decompiler.TypeSystem.MainModule.Compilation.FindType(new FullTypeName(fullTypeName));
            var typeDefinition = typeInfo?.GetDefinition();
            if (typeDefinition is null)
            {
                return Task.FromResult(
                    ToolTelemetry.TraceFailureAndReturn(
                        nameof(DecompileType),
                        $"Type `{fullTypeName}` was not found in assembly `{Path.GetFileName(dllPath)}`."));
            }

            cancellationToken.ThrowIfCancellationRequested();
            var code = session.FormatCode(decompiler.DecompileType(typeDefinition.FullTypeName));
            if (string.IsNullOrWhiteSpace(code))
            {
                return Task.FromResult(
                    ToolTelemetry.TraceFailureAndReturn(
                        nameof(DecompileType),
                        $"Type `{fullTypeName}` was resolved but decompilation returned empty output."));
            }

            var lineCount = 1;
            foreach (var ch in code)
            {
                if (ch == '\n')
                {
                    lineCount++;
                }
            }

            if (lineCount > maxAllowedLines)
            {
                return Task.FromResult(
                    ToolTelemetry.TraceFailureAndReturn(
                        nameof(DecompileType),
                        $"Error: The requested type is too large ({lineCount} lines) to be fully decompiled into the context window. Please use `GetDecompiledClassSkeleton` to view its structure, and `GetDecompiledMethodBody` to inspect specific methods."));
            }

            return Task.FromResult(
                ToolTelemetry.TraceAndReturn(
                    nameof(DecompileType),
                    AppendUnresolvedReferencesNote(code.TrimEnd(), session)));
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(DecompileType), "DecompileType was cancelled."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DecompileType failed for {AssemblyName}::{FullTypeName}", assemblyName, fullTypeName);
            return Task.FromResult(
                ToolTelemetry.TraceFailureAndReturn(
                    nameof(DecompileType),
                    FormatDecompilerToolError(assemblyName, assemblyPath, $"Failed to decompile type `{fullTypeName}`", ex)));
        }
    }

    [McpServerTool(Name = "get_decompiled_class_skeleton", Title = "Get decompiled type skeleton")]
    [Description("External type signatures. Uses loaded project references by default. Supply assemblyPath for standalone use.")]
    public async Task<string> GetDecompiledClassSkeleton(
        [Description("Assembly simple name. Requires load_workspace.")] string? assemblyName = null,
        [Description("Absolute DLL path. Takes precedence over assemblyName.")] string? assemblyPath = null,
        [Description("Exact reflection name, e.g. System.TimeProvider.")] string fullTypeName = "",
        [Description("Exact project name or project file path. Omit with assemblyName or assemblyPath.")] string? project = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullTypeName))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetDecompiledClassSkeleton), "Error: `fullTypeName` is empty.");
            }

            var byType = string.IsNullOrWhiteSpace(assemblyName) && string.IsNullOrWhiteSpace(assemblyPath);
            if (!byType && project is not null)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(GetDecompiledClassSkeleton),
                    "Error: `project` cannot be combined with `assemblyName` or `assemblyPath`.");
            }

            using var references = byType ? new WorkspaceAssemblyResolver(cancellationToken) : null;
            if (byType)
            {
                await _solutionManager.EnsureDiskChangesAppliedAsync(cancellationToken).ConfigureAwait(false);
            }

            var solution = _solutionManager.GetCurrentSolution();
            var resolved = references is null
                ? AssemblyReferenceResolver.Resolve(solution, assemblyName, assemblyPath)
                : await references.ResolveTypeAsync(
                    solution,
                    _solutionManager.GetLoadedWorkspacePath(),
                    project,
                    fullTypeName).ConfigureAwait(false);
            var warning = references is { UnreadableReferences: > 0 }
                ? $" Unreadable assembly references skipped: {references.UnreadableReferences}."
                : string.Empty;
            if (!resolved.Success)
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetDecompiledClassSkeleton), resolved.ErrorMessage + warning);
            }

            var dllPath = resolved.DllPath!;
            cancellationToken.ThrowIfCancellationRequested();
            var session = byType ? null : DecompilerHost.Create(dllPath);
            var module = (session?.Decompiler.TypeSystem ?? references!.CreateTypeSystem(dllPath)).MainModule;
            var typeDefinition = module.Compilation.FindType(new FullTypeName(fullTypeName))?.GetDefinition();
            if (typeDefinition is null || (byType && typeDefinition.ParentModule != module))
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(GetDecompiledClassSkeleton),
                    $"Type `{fullTypeName}` was not found in assembly `{Path.GetFileName(dllPath)}`.");
            }

            var typeName = BuildTypeName(typeDefinition.Name, typeDefinition.TypeParameters.Select(tp => tp.Name));
            var namespaceName = string.IsNullOrWhiteSpace(typeDefinition.Namespace) ? null : typeDefinition.Namespace;
            var typeAccessibility = GetAccessibilityKeyword(typeDefinition.Accessibility);
            var typeKind = typeDefinition.Kind == DecompilerTypeKind.Interface ? "interface" : "class";

            var fields = typeDefinition.Fields
                .Where(static field => IsPublicOrProtected(field.Accessibility) && !IsCompilerGeneratedName(field.Name))
                .OrderBy(field => field.Name, StringComparer.Ordinal)
                .ToList();
            var properties = typeDefinition.Properties
                .Where(static property => IsPublicOrProtected(property.Accessibility) && !IsCompilerGeneratedName(property.Name))
                .OrderBy(property => property.Name, StringComparer.Ordinal)
                .ToList();
            var methods = typeDefinition.Methods
                .Where(static method =>
                    IsPublicOrProtected(method.Accessibility)
                    && !method.IsAccessor
                    && !method.IsOperator
                    && !IsCompilerGeneratedName(method.Name))
                .OrderBy(method => method.Name, StringComparer.Ordinal)
                .ThenBy(method => method.Parameters.Count)
                .ToList();

            var sb = new StringBuilder();
            if (byType)
            {
                sb.AppendLine($"// External assembly: {module.AssemblyName}, Version={module.AssemblyVersion} at `{dllPath}`{warning}");
            }

            if (namespaceName is not null)
            {
                sb.Append("namespace ").Append(namespaceName).AppendLine(";");
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(typeAccessibility))
            {
                sb.Append(typeAccessibility).Append(' ');
            }

            sb.Append(typeKind).Append(' ').Append(typeName).AppendLine();
            sb.AppendLine("{");

            // IType.ToString() includes metadata tokens and uses reflection notation for generics.
            // See docs/archive/readme-demo-defects/validation.md (D-04).
            var typeBuilder = new TypeSystemAstBuilder { ShowConstantValues = false };
            foreach (var field in fields)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sb.Append("    ")
                    .Append(FormatModifiers(field.Accessibility, field.IsStatic))
                    .Append(FormatSkeletonMemberType(typeBuilder, field.Type, field.ReturnTypeIsRefReadOnly))
                    .Append(' ')
                    .Append(field.Name)
                    .AppendLine(";");
            }

            foreach (var property in properties)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var getter = property.Getter is null ? string.Empty : "get; ";
                var setter = property.Setter is null ? string.Empty : "set; ";
                sb.Append("    ")
                    .Append(FormatModifiers(property.Accessibility, property.IsStatic))
                    .Append(FormatSkeletonMemberType(typeBuilder, property.ReturnType, property.ReturnTypeIsRefReadOnly))
                    .Append(' ')
                    .Append(property.Name)
                    .Append(" { ")
                    .Append(getter)
                    .Append(setter)
                    .AppendLine("}");
            }

            foreach (var method in methods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var methodName = method.IsConstructor ? typeDefinition.Name : method.Name;
                var typeParameters = method.TypeParameters.Count == 0
                    ? string.Empty
                    : $"<{string.Join(", ", method.TypeParameters.Select(tp => tp.Name))}>";
                var returnType = method.IsConstructor
                    ? string.Empty
                    : $"{FormatSkeletonMemberType(typeBuilder, method.ReturnType, method.ReturnTypeIsRefReadOnly)} ";
                var parameters = string.Join(", ", method.Parameters.Select(parameter => FormatSkeletonParameter(parameter, typeBuilder)));

                sb.Append("    ")
                    .Append(FormatModifiers(method.Accessibility, method.IsStatic))
                    .Append(returnType)
                    .Append(methodName)
                    .Append(typeParameters)
                    .Append('(')
                    .Append(parameters)
                    .AppendLine(");");
            }

            if (fields.Count == 0 && properties.Count == 0 && methods.Count == 0)
            {
                sb.AppendLine("    // No public/protected fields, properties, or methods.");
            }

            sb.AppendLine("}");
            var unresolved = session?.UnresolvedReferences ?? references!.UnresolvedReferences;
            return ToolTelemetry.TraceAndReturn(
                nameof(GetDecompiledClassSkeleton),
                AppendUnresolvedReferencesNote(sb.ToString().TrimEnd(), unresolved));
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(nameof(GetDecompiledClassSkeleton), "GetDecompiledClassSkeleton was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetDecompiledClassSkeleton failed for {AssemblyName}::{FullTypeName}", assemblyName, fullTypeName);
            return ToolTelemetry.TraceFailureAndReturn(
                nameof(GetDecompiledClassSkeleton),
                FormatDecompilerToolError(assemblyName, assemblyPath, $"Failed to build skeleton for `{fullTypeName}`", ex));
        }
    }

    [McpServerTool(Name = "get_decompiled_method_body", Title = "Get decompiled method body")]
    [Description(
        "Decompiles named method overloads from an external assembly. load_workspace is required when using assemblyName only.")]
    public Task<string> GetDecompiledMethodBody(
        [Description("Assembly simple name without .dll. Omit when assemblyPath is set.")] string? assemblyName = null,
        [Description("Absolute path to a .dll. Bypasses workspace resolve.")] string? assemblyPath = null,
        [Description("Full type name with namespace.")] string fullTypeName = "",
        [Description("Method name. All overloads with this name are returned.")] string methodName = "",
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullTypeName))
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(GetDecompiledMethodBody), "Error: `fullTypeName` is empty."));
            }

            if (string.IsNullOrWhiteSpace(methodName))
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(GetDecompiledMethodBody), "Error: `methodName` is empty."));
            }

            var solution = _solutionManager.GetCurrentSolution();
            var resolved = AssemblyReferenceResolver.Resolve(solution, assemblyName, assemblyPath);
            if (!resolved.Success)
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(GetDecompiledMethodBody), resolved.ErrorMessage!));
            }

            var dllPath = resolved.DllPath!;
            cancellationToken.ThrowIfCancellationRequested();
            var session = DecompilerHost.Create(dllPath);
            var decompiler = session.Decompiler;
            var typeInfo = decompiler.TypeSystem.MainModule.Compilation.FindType(new FullTypeName(fullTypeName));
            var typeDefinition = typeInfo?.GetDefinition();
            if (typeDefinition is null)
            {
                return Task.FromResult(
                    ToolTelemetry.TraceFailureAndReturn(
                        nameof(GetDecompiledMethodBody),
                        $"Type `{fullTypeName}` was not found in assembly `{Path.GetFileName(dllPath)}`."));
            }

            var targetMethodName = methodName.Trim();
            var matches = typeDefinition.Methods
                .Where(method =>
                    !method.IsAccessor
                    && string.Equals(method.Name, targetMethodName, StringComparison.Ordinal))
                .OrderBy(method => method.Parameters.Count)
                .ToList();

            if (matches.Count == 0)
            {
                return Task.FromResult(
                    ToolTelemetry.TraceFailureAndReturn(
                        nameof(GetDecompiledMethodBody),
                        $"Method `{targetMethodName}` was not found in type `{fullTypeName}`."));
            }

            var chunks = new List<string>(matches.Count);
            foreach (var method in matches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var snippet = session.FormatCode(decompiler.Decompile(method.MetadataToken));
                if (string.IsNullOrWhiteSpace(snippet))
                {
                    continue;
                }

                chunks.Add(snippet.TrimEnd());
            }

            if (chunks.Count == 0)
            {
                return Task.FromResult(
                    ToolTelemetry.TraceFailureAndReturn(
                        nameof(GetDecompiledMethodBody),
                        $"Method `{targetMethodName}` was found ({matches.Count} overload(s)), but decompilation returned empty output."));
            }

            var payload = string.Join($"{Environment.NewLine}{Environment.NewLine}---{Environment.NewLine}{Environment.NewLine}", chunks);
            return Task.FromResult(
                ToolTelemetry.TraceAndReturn(
                    nameof(GetDecompiledMethodBody),
                    AppendUnresolvedReferencesNote(payload, session)));
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(GetDecompiledMethodBody), "GetDecompiledMethodBody was cancelled."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetDecompiledMethodBody failed for {AssemblyName}::{FullTypeName}.{MethodName}", assemblyName, fullTypeName, methodName);
            return Task.FromResult(
                ToolTelemetry.TraceFailureAndReturn(
                    nameof(GetDecompiledMethodBody),
                    FormatDecompilerToolError(
                        assemblyName,
                        assemblyPath,
                        $"Failed to decompile method `{methodName}` from `{fullTypeName}`",
                        ex)));
        }
    }

    private static string ProjectLabel(Document document) =>
        NavigationListingHelper.FormatReferenceProjects(document, [document.Project]) ?? document.Project.Name;

    private static async Task<string?> AppendCompilationContextAsync(
        StringBuilder report,
        Document[] documents,
        int lineNumber,
        CancellationToken cancellationToken)
    {
        report.AppendLine($"Conditional compilation at line {lineNumber} (symbols at start of line):");
        foreach (var file in documents)
        {
            var project = ProjectLabel(file);
            var text = await file.GetTextAsync(cancellationToken);
            if (!SourcePositionHelper.TryGetLine(text, lineNumber, out var line, out var error))
            {
                return $"`{project}`: {error}";
            }

            if (await file.GetSyntaxRootAsync(cancellationToken) is not CSharpSyntaxNode root)
            {
                return $"Could not obtain a C# syntax tree for `{file.FilePath}` in `{project}`.";
            }

            var state = PreprocessorContext.IsDisabled(root, line.Start) ? "inactive" : "active";
            var symbols = string.Join(", ", PreprocessorContext.GetActiveSymbols(root, line.Start, cancellationToken));
            report.AppendLine($"- `{project}`: {state}. Active symbols: {(symbols.Length == 0 ? "(none)" : symbols)}");
        }

        return null;
    }

    private static void AppendDiagnostics(
        StringBuilder report,
        SemanticModel model,
        string fullPath,
        CancellationToken cancellationToken)
    {
        var diagnostics = model.GetDiagnostics(cancellationToken: cancellationToken)
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToArray();
        if (diagnostics.Length == 0)
        {
            report.Append($"No compiler errors or warnings found for `{fullPath}`.");
            return;
        }

        report.Append($"Diagnostics for `{fullPath}` ({diagnostics.Length}). Use get_code_fixes with diagnosticId, line, and column.");
        foreach (var diagnostic in diagnostics)
        {
            var start = diagnostic.Location.GetLineSpan().StartLinePosition;
            report.AppendLine();
            report.Append($"[{diagnostic.Severity}] Line {start.Line + 1}, Col {start.Character + 1}: ({diagnostic.Id}) {diagnostic.GetMessage()}");
        }
    }

    private static string FormatDecompilerToolError(
        string? assemblyName,
        string? assemblyPath,
        string preamble,
        Exception ex)
    {
        var dllHint = !string.IsNullOrWhiteSpace(assemblyPath)
            ? Path.GetFullPath(assemblyPath.Trim())
            : assemblyName;
        var detail = !string.IsNullOrWhiteSpace(assemblyPath)
            ? DecompilerHost.FormatResolveError(ex, Path.GetFullPath(assemblyPath.Trim()), null)
            : ex.Message;
        return $"{preamble} from `{dllHint}`: {detail}";
    }

    private static string AppendUnresolvedReferencesNote(string payload, DecompilerSession session) =>
        AppendUnresolvedReferencesNote(payload, session.UnresolvedReferences);

    private static string AppendUnresolvedReferencesNote(string payload, IReadOnlyList<string> unresolved)
    {
        var note = DecompilerHost.FormatUnresolvedReferencesNote(unresolved);
        return note.Length == 0 ? payload : $"{payload}{Environment.NewLine}{Environment.NewLine}{note}";
    }

    private static bool IsCompilerGeneratedName(string value)
    {
        return value.Contains('<', StringComparison.Ordinal) || value.Contains('>', StringComparison.Ordinal);
    }

    private static string BuildTypeName(string name, IEnumerable<string> typeParameterNames)
    {
        var cleanedName = name;
        var genericTickIndex = cleanedName.IndexOf('`', StringComparison.Ordinal);
        if (genericTickIndex >= 0)
        {
            cleanedName = cleanedName[..genericTickIndex];
        }

        var parameters = typeParameterNames.ToList();
        if (parameters.Count == 0)
        {
            return cleanedName;
        }

        return $"{cleanedName}<{string.Join(", ", parameters)}>";
    }

    private static string FormatSkeletonMemberType(TypeSystemAstBuilder typeBuilder, IType type, bool isRefReadOnly)
    {
        var declaration = typeBuilder.ConvertType(type);
        if (isRefReadOnly && declaration is ComposedType { HasRefSpecifier: true } byRefType)
        {
            byRefType.HasReadOnlySpecifier = true;
        }

        return declaration.ToString();
    }

    private static string FormatSkeletonParameter(IParameter parameter, TypeSystemAstBuilder typeBuilder)
    {
        var declaration = typeBuilder.ConvertParameter(parameter);
        if (string.IsNullOrWhiteSpace(declaration.Name))
        {
            declaration.Name = "arg";
        }

        return declaration.ToString();
    }

    private static string FormatModifiers(DecompilerAccessibility accessibility, bool isStatic)
    {
        var access = GetAccessibilityKeyword(accessibility);
        if (isStatic)
        {
            return string.IsNullOrWhiteSpace(access) ? "static " : $"{access} static ";
        }

        return string.IsNullOrWhiteSpace(access) ? string.Empty : $"{access} ";
    }

    private static string GetAccessibilityKeyword(DecompilerAccessibility accessibility)
    {
        return accessibility switch
        {
            DecompilerAccessibility.Public => "public",
            DecompilerAccessibility.Protected => "protected",
            DecompilerAccessibility.ProtectedAndInternal => "protected internal",
            DecompilerAccessibility.ProtectedOrInternal => "protected internal",
            _ => string.Empty
        };
    }

    private static bool IsVisibleClassOrInterface(ITypeDefinition typeDef)
    {
        if (typeDef.Name.Contains('<', StringComparison.Ordinal) || typeDef.Name.Contains('>', StringComparison.Ordinal))
        {
            return false;
        }

        if (typeDef.Kind is not (DecompilerTypeKind.Class or DecompilerTypeKind.Interface))
        {
            return false;
        }

        return IsPublicOrProtected(typeDef.Accessibility);
    }

    private static bool IsPublicOrProtected(DecompilerAccessibility accessibility)
    {
        return accessibility == DecompilerAccessibility.Public
            || accessibility == DecompilerAccessibility.Protected
            || accessibility == DecompilerAccessibility.ProtectedAndInternal
            || accessibility == DecompilerAccessibility.ProtectedOrInternal;
    }

    private sealed class ClassSkeletonWalker : CSharpSyntaxWalker
    {
        private readonly StringBuilder _builder = new();
        private int _indentLevel;

        public string GetText() => _builder.ToString().TrimEnd();

        public override void VisitCompilationUnit(CompilationUnitSyntax node)
        {
            // The first assembly attribute can own the #endregion that closes the imports.
            WriteUsings(node.Usings);
            foreach (var attributeList in node.AttributeLists)
            {
                WriteRegions(attributeList.GetLeadingTrivia());
                WriteLine(attributeList.ToString().Trim());
            }

            if (node.AttributeLists.Count > 0 || node.Usings.Count > 0)
            {
                WriteLine();
            }

            foreach (var member in node.Members)
            {
                Visit(WriteLeadingRegions(member));
            }

            WriteRegions(node.EndOfFileToken.LeadingTrivia);
        }

        public override void VisitNamespaceDeclaration(NamespaceDeclarationSyntax node)
        {
            WriteLine($"namespace {node.Name}");
            WriteLine("{");
            _indentLevel++;
            WriteUsings(node.Usings);
            foreach (var member in node.Members)
            {
                Visit(WriteLeadingRegions(member));
            }

            WriteRegions(node.CloseBraceToken.LeadingTrivia);
            _indentLevel--;
            WriteLine("}");
            WriteLine();
        }

        public override void VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
        {
            WriteLine($"namespace {node.Name};");
            WriteLine();
            WriteUsings(node.Usings);
            foreach (var member in node.Members)
            {
                Visit(WriteLeadingRegions(member));
            }
        }

        public override void VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            WriteLine(BuildTypeHeader(node.AttributeLists, node.Modifiers, "class", node.Identifier.Text, node.TypeParameterList, node.BaseList, node.ConstraintClauses));
            WriteLine("{");
            _indentLevel++;
            WriteMemberSkeletons(node);
            _indentLevel--;
            WriteLine("}");
            WriteLine();
        }

        public override void VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
        {
            WriteLine(BuildTypeHeader(node.AttributeLists, node.Modifiers, "interface", node.Identifier.Text, node.TypeParameterList, node.BaseList, node.ConstraintClauses));
            WriteLine("{");
            _indentLevel++;
            WriteMemberSkeletons(node);
            _indentLevel--;
            WriteLine("}");
            WriteLine();
        }

        public override void VisitStructDeclaration(StructDeclarationSyntax node)
        {
            WriteLine(BuildTypeHeader(node.AttributeLists, node.Modifiers, "struct", node.Identifier.Text, node.TypeParameterList, node.BaseList, node.ConstraintClauses));
            WriteLine("{");
            _indentLevel++;
            WriteMemberSkeletons(node);
            _indentLevel--;
            WriteLine("}");
            WriteLine();
        }

        public override void VisitRecordDeclaration(RecordDeclarationSyntax node)
        {
            WriteLine(BuildRecordHeader(node, GetRecordKindLabel(node)));
            WriteLine("{");
            _indentLevel++;
            WriteMemberSkeletons(node);
            _indentLevel--;
            WriteLine("}");
            WriteLine();
        }

        private void WriteUsings(SyntaxList<UsingDirectiveSyntax> usings)
        {
            foreach (var usingDirective in usings)
            {
                WriteRegions(usingDirective.GetLeadingTrivia());
                WriteLine(usingDirective.ToString().Trim());
            }
        }

        private void WriteMemberSkeletons(TypeDeclarationSyntax type)
        {
            foreach (var member in type.Members)
            {
                switch (WriteLeadingRegions(member))
                {
                    case FieldDeclarationSyntax field:
                        WriteLine(ToSingleLine(field));
                        break;
                    case PropertyDeclarationSyntax property:
                        WriteLine(ToSingleLine(SanitizeProperty(property)));
                        break;
                    case MethodDeclarationSyntax method:
                        WriteLine(ToSingleLine(SanitizeMethod(method)));
                        break;
                    case ConstructorDeclarationSyntax ctor:
                        WriteLine(ToSingleLine(SanitizeConstructor(ctor)));
                        break;
                    case ClassDeclarationSyntax nestedClass:
                        VisitClassDeclaration(nestedClass);
                        break;
                    case InterfaceDeclarationSyntax nestedInterface:
                        VisitInterfaceDeclaration(nestedInterface);
                        break;
                    case StructDeclarationSyntax nestedStruct:
                        VisitStructDeclaration(nestedStruct);
                        break;
                    case RecordDeclarationSyntax nestedRecord:
                        VisitRecordDeclaration(nestedRecord);
                        break;
                }
            }

            // A region after the last member belongs to the closing brace.
            WriteRegions(type.CloseBraceToken.LeadingTrivia);
        }

        private MemberDeclarationSyntax WriteLeadingRegions(MemberDeclarationSyntax member)
        {
            // Single-line normalization would put the next signature inside the directive.
            // See docs/field-feedback-2026-12/verification-175/skeletons.md.
            var leading = member.GetLeadingTrivia();
            if (!leading.Any(IsRegion))
            {
                return member;
            }

            WriteRegions(leading);
            return member.WithLeadingTrivia(leading.Where(trivia => !IsRegion(trivia)));
        }

        private void WriteRegions(SyntaxTriviaList leading)
        {
            foreach (var trivia in leading)
            {
                if (IsRegion(trivia))
                {
                    WriteLine(trivia.ToFullString().Trim());
                }
            }
        }

        private static bool IsRegion(SyntaxTrivia trivia) =>
            trivia.IsKind(SyntaxKind.RegionDirectiveTrivia) || trivia.IsKind(SyntaxKind.EndRegionDirectiveTrivia);

        private static string GetRecordKindLabel(RecordDeclarationSyntax node)
        {
            return node.Kind() switch
            {
                SyntaxKind.RecordStructDeclaration => "record struct",
                _ => "record"
            };
        }

        private static string BuildRecordHeader(RecordDeclarationSyntax node, string keyword)
        {
            var parts = new List<string>();

            foreach (var attributeList in node.AttributeLists)
            {
                parts.Add(attributeList.ToFullString().Trim());
            }

            if (node.Modifiers.Count > 0)
            {
                parts.Add(string.Join(" ", node.Modifiers.Select(m => m.Text)));
            }

            parts.Add(keyword);
            parts.Add(node.Identifier.Text);

            if (node.TypeParameterList is not null)
            {
                parts.Add(node.TypeParameterList.ToFullString().Trim());
            }

            if (node.ParameterList is not null && node.ParameterList.Parameters.Count > 0)
            {
                parts.Add(node.ParameterList.ToFullString().Trim());
            }

            if (node.BaseList is not null)
            {
                parts.Add(node.BaseList.ToFullString().Trim());
            }

            if (node.ConstraintClauses.Count > 0)
            {
                parts.Add(string.Join(" ", node.ConstraintClauses.Select(c => c.ToFullString().Trim())));
            }

            return string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        private static string BuildTypeHeader(
            SyntaxList<AttributeListSyntax> attributes,
            SyntaxTokenList modifiers,
            string keyword,
            string identifier,
            TypeParameterListSyntax? typeParameters,
            BaseListSyntax? baseList,
            SyntaxList<TypeParameterConstraintClauseSyntax> constraints)
        {
            var parts = new List<string>();

            foreach (var attributeList in attributes)
            {
                parts.Add(attributeList.ToFullString().Trim());
            }

            if (modifiers.Count > 0)
            {
                parts.Add(string.Join(" ", modifiers.Select(m => m.Text)));
            }

            parts.Add(keyword);
            parts.Add(identifier);

            if (typeParameters is not null)
            {
                parts.Add(typeParameters.ToFullString().Trim());
            }

            if (baseList is not null)
            {
                parts.Add(baseList.ToFullString().Trim());
            }

            if (constraints.Count > 0)
            {
                parts.Add(string.Join(" ", constraints.Select(c => c.ToFullString().Trim())));
            }

            return string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        private static MethodDeclarationSyntax SanitizeMethod(MethodDeclarationSyntax method)
        {
            return method
                .WithBody(null)
                .WithExpressionBody(null)
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
        }

        private static ConstructorDeclarationSyntax SanitizeConstructor(ConstructorDeclarationSyntax ctor)
        {
            return ctor
                .WithBody(null)
                .WithExpressionBody(null)
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
        }

        private static PropertyDeclarationSyntax SanitizeProperty(PropertyDeclarationSyntax property)
        {
            if (property.ExpressionBody is not null)
            {
                return property
                    .WithExpressionBody(null)
                    .WithInitializer(null)
                    .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
            }

            if (property.AccessorList is null)
            {
                return property;
            }

            var sanitizedAccessors = property.AccessorList.Accessors.Select(accessor =>
                accessor
                    .WithBody(null)
                    .WithExpressionBody(null)
                    .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken)));

            return property.WithAccessorList(SyntaxFactory.AccessorList(SyntaxFactory.List(sanitizedAccessors)));
        }

        private static string ToSingleLine(SyntaxNode node)
        {
            return node.NormalizeWhitespace(eol: " ", indentation: string.Empty)
                .ToFullString()
                .Trim();
        }

        private void WriteLine(string? text = null)
        {
            if (string.IsNullOrEmpty(text))
            {
                _builder.AppendLine();
                return;
            }

            _builder.Append(' ', _indentLevel * 4);
            _builder.AppendLine(text);
        }
    }
}
