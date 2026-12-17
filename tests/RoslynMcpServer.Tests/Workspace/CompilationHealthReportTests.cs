using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace RoslynMcpServer.Tests.Workspace;

public sealed class CompilationHealthReportTests
{
    [Fact]
    public void Clean_snapshot_has_no_compiler_errors_or_warnings()
    {
        var compilation = Compile("public class Source { }");
        var report = CompilationHealthReport.Format(compilation, CancellationToken.None);

        Assert.Contains("loaded Roslyn snapshot", report);
        Assert.Contains("Errors: 0. Warnings: 0.", report);
        Assert.DoesNotContain("Missing core type", report);
        Assert.DoesNotContain("CS0518", report);
    }

    [Fact]
    public void Unresolved_types_and_warnings_are_counted_separately_with_a_bounded_example()
    {
        var warning = new string('w', 2000);
        var compilation = Compile($$"""
            #warning {{warning}}
            public class Source
            {
                public FirstMissing First;
                public SecondMissing Second;
            }
            """);
        var report = CompilationHealthReport.Format(compilation, CancellationToken.None);

        Assert.Contains("Errors: 2. Warnings: 1.", report);
        Assert.Contains("Unresolved type or reference diagnostics: 2.", report);
        Assert.Matches(@"Error CS0246 \(2\): Source\.cs\([45],12\)", report);
        Assert.NotEqual(
            report.Contains("FirstMissing", StringComparison.Ordinal),
            report.Contains("SecondMissing", StringComparison.Ordinal));
        Assert.Contains("Warning CS1030 (1)", report);
        Assert.DoesNotContain(warning, report);
    }

    [Fact]
    public void Long_paths_keep_the_filename_coordinates_and_message_in_the_example()
    {
        var path = new string('a', 500) + "/Nested/Source.cs";
        var compilation = Compile("""
            public class Source
            {
                public MissingType Field;
            }
            """, path);
        var report = CompilationHealthReport.Format(compilation, CancellationToken.None);

        Assert.DoesNotContain(path, report);
        Assert.Contains("/Nested/Source.cs(3,12):", report);
        Assert.Contains("MissingType", report);
    }

    [Fact]
    public void Missing_core_library_reports_predefined_types_including_boolean()
    {
        var compilation = Compile("public class Source { public bool Ready => true; }").RemoveAllReferences();
        var report = CompilationHealthReport.Format(compilation, CancellationToken.None);

        Assert.Contains("Error CS0518", report);
        Assert.DoesNotContain("Missing predefined type diagnostics: 0.", report);
        Assert.Contains("Missing core type: System.Object.", report);
        Assert.Contains("Missing core type: System.Boolean.", report);
        Assert.Contains("includeMetadataReferences=true", report);
    }

    [Fact]
    public void Missing_metadata_without_source_location_is_counted_and_names_the_reference()
    {
        var compilation = Compile("public class Source { }").AddReferences(new MissingAssemblyReference());
        var report = CompilationHealthReport.Format(compilation, CancellationToken.None);

        Assert.Contains("Errors: 1. Warnings: 0.", report);
        Assert.Contains("Unresolved type or reference diagnostics: 1.", report);
        Assert.Contains("Error CS0006 (1): (no source location)", report);
        Assert.Contains("Missing.dll", report);
    }

    [Fact]
    public void Unavailable_compilation_does_not_report_zero_errors()
    {
        var report = CompilationHealthReport.Format(null, CancellationToken.None);

        Assert.Contains("Compilation health unavailable", report);
        Assert.DoesNotContain("Errors: 0", report);
    }

    private static CSharpCompilation Compile(string source, string path = "Source.cs") =>
        CSharpCompilation.Create(
            "Sample",
            [CSharpSyntaxTree.ParseText(source, path: path)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    private sealed class MissingAssemblyReference(MetadataReferenceProperties properties = default)
        : PortableExecutableReference(properties, fullPath: Path.Combine(Path.GetTempPath(), "Missing.dll"))
    {
        protected override DocumentationProvider CreateDocumentationProvider() => DocumentationProvider.Default;

        protected override PortableExecutableReference WithPropertiesImpl(MetadataReferenceProperties properties) =>
            new MissingAssemblyReference(properties);

        protected override Metadata GetMetadataImpl() => throw new FileNotFoundException("Missing.dll", FilePath);
    }
}
