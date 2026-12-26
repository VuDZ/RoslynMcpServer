using System.ComponentModel;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Navigation;

public sealed class NavigationPositionTests
{
    [Theory]
    [InlineData(nameof(NavigationTools.FindSymbolDefinition))]
    [InlineData(nameof(NavigationTools.FindSymbolReferences))]
    public async Task Line_without_column_requires_a_unique_identifier_name(string toolName)
    {
        var tools = new NavigationTools(SolutionManagerTestFactory.Create(), NullLogger<NavigationTools>.Instance);
        var result = toolName == nameof(NavigationTools.FindSymbolDefinition)
            ? await tools.FindSymbolDefinition(filePath: "Sample.cs", line: 1)
            : await tools.FindSymbolReferences(filePath: "Sample.cs", line: 1);

        Assert.Contains("provide `symbolName`", result, StringComparison.Ordinal);
        Assert.Contains("exactly one identifier", result, StringComparison.Ordinal);
        Assert.Contains("pass `column`", result, StringComparison.Ordinal);

        var parameters = typeof(NavigationTools).GetMethod(toolName)!.GetParameters();
        var column = parameters.Single(parameter => parameter.Name == "column");
        var description = column.GetCustomAttribute<DescriptionAttribute>()!.Description;
        Assert.Contains("symbolName", description, StringComparison.Ordinal);
        Assert.Contains("exactly one identifier", description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bound_metadata_symbol_points_to_reference_search_at_the_same_position()
    {
        using var workspace = new AdhocWorkspace();
        var (symbol, _, error) = await ResolveMarkedNameAsync(workspace, "class Test { System.$$String field; }");

        Assert.Null(error);
        Assert.NotNull(symbol);
        Assert.True(symbol.Locations.All(location => location.IsInMetadata));
        var result = DefinitionLocationFormatter.FormatNoSourceLocations(symbol);
        Assert.Contains("Full name: System.String", result, StringComparison.Ordinal);
        Assert.Contains("no in-source locations", result, StringComparison.Ordinal);
        Assert.Contains("`find_symbol_references` with the same `filePath`, `line` and `column`", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Receiver", "item.$$Missing()")]
    [InlineData("Receiver", "Wrap(item.$$Missing())")]
    [InlineData("Receiver", "item.$$Missing<int>() == true")]
    [InlineData("Receiver", "item?.$$Missing() ?? false")]
    [InlineData("UnknownType", "item.$$Match(1)")]
    [InlineData("Receiver", "missing.$$Check(1)")]
    [InlineData("Receiver", "item.$$Choose(default)")]
    [InlineData("Receiver", "item.$$Check()")]
    public async Task Unbound_or_ambiguous_call_does_not_select_a_candidate_or_enclosing_expression(
        string receiverType,
        string expression)
    {
        using var workspace = new AdhocWorkspace();
        var source = $$"""
            class Receiver
            {
                public bool Choose(int value) => true;
                public bool Choose(string value) => false;
                public bool Check(int value) => true;
            }

            static class Extensions
            {
                public static bool Match(this Receiver item, int value) => true;
            }

            class Probe
            {
                static bool Wrap(bool value) => value;
                System.Func<bool> Create({{receiverType}} item) => () => {{expression}};
            }
            """;

        var (symbol, position, error) = await ResolveMarkedNameAsync(workspace, source);

        Assert.Null(symbol);
        Assert.NotNull(position);
        Assert.NotNull(error);
        Assert.Contains($"line {position.Line}, column {position.Column}", error, StringComparison.Ordinal);
        Assert.Contains($"`{position.IdentifierToken.Text}`", error, StringComparison.Ordinal);
        Assert.Contains("get_diagnostics_for_file", error, StringComparison.Ordinal);
        Assert.Contains("search_code", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("$$Alias item = new Receiver();", SymbolKind.NamedType, "Receiver")]
    [InlineData("$$Receiver item = new Receiver();", SymbolKind.NamedType, "Receiver")]
    [InlineData("var item = $$new Receiver();", SymbolKind.Method, ".ctor")]
    [InlineData("var $$item = new Receiver();", SymbolKind.Local, "item")]
    [InlineData("var result = receiver.$$Choose(1);", SymbolKind.Method, "Choose")]
    [InlineData("var name = nameof(Receiver.$$Check);", SymbolKind.Method, "Check")]
    [InlineData("System.Func<bool> test = () => receiver.$$Match<int>(1);", SymbolKind.Method, "Match")]
    public async Task Bound_names_keep_their_own_symbols(string statement, SymbolKind kind, string name)
    {
        using var workspace = new AdhocWorkspace();
        var source = $$"""
            using Alias = Demo.Receiver;
            namespace Demo;

            class Receiver
            {
                public Receiver() { }
                public bool Choose(int value) => true;
                public bool Choose(string value) => false;
                public bool Check(int value) => true;
            }

            static class Extensions
            {
                public static bool Match<T>(this Receiver item, T value) => true;
                public static void Run(Receiver receiver)
                {
                    {{statement}}
                }
            }
            """;

        var (symbol, _, error) = await ResolveMarkedNameAsync(workspace, source);

        Assert.Null(error);
        Assert.NotNull(symbol);
        Assert.Equal(kind, symbol.Kind);
        Assert.Equal(name, symbol.Name);
    }

    private static Task<(ISymbol? Symbol, SourcePositionHelper.PositionResolution? Position, string? Error)> ResolveMarkedNameAsync(
        AdhocWorkspace workspace,
        string source)
    {
        var offset = source.IndexOf("$$", StringComparison.Ordinal);
        Assert.True(offset >= 0);
        var text = SourceText.From(source.Remove(offset, 2));
        var location = text.Lines.GetLinePosition(offset);
        var document = workspace.AddProject("Sample", LanguageNames.CSharp)
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddDocument("Sample.cs", text, filePath: Path.Combine(Path.GetTempPath(), "Sample.cs"));
        return SourcePositionHelper.ResolveSymbolInDocumentAsync(
            document,
            symbolName: null,
            location.Line + 1,
            location.Character + 1);
    }
}
