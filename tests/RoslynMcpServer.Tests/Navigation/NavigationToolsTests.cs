using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Config;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Navigation;

[Collection("NavigationOverflowStore")]
public sealed class NavigationToolsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_coordinates_without_name_select_the_requested_overload(bool references)
    {
        await using var fixture = await Fixture.CreateAsync();
        var (line, column) = fixture.Position("Work(1)");

        var result = references
            ? await fixture.Tools.FindSymbolReferences(filePath: fixture.SourcePath, line: line, column: column)
            : await fixture.Tools.FindSymbolDefinition(filePath: fixture.SourcePath, line: line, column: column);

        if (references)
        {
            Assert.Contains("Found 1 usages for 'Work'", result, StringComparison.Ordinal);
            Assert.Contains($"{fixture.SourcePath}:{line}:{column}", result, StringComparison.Ordinal);
        }
        else
        {
            var (declarationLine, declarationColumn) = fixture.Position("Work(int value)");
            Assert.Contains("Found 1 declaration entry", result, StringComparison.Ordinal);
            Assert.Contains($"  Line: {declarationLine}", result, StringComparison.Ordinal);
            Assert.Contains($"  Column: {declarationColumn}", result, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task File_and_name_work_with_and_without_line(bool references, bool withLine)
    {
        await using var fixture = await Fixture.CreateAsync();
        var name = withLine ? "Work" : "Run";
        var (usageLine, _) = fixture.Position("Work(1)");
        int? line = withLine ? usageLine : null;

        var result = references
            ? await fixture.Tools.FindSymbolReferences(name, filePath: fixture.SourcePath, line: line)
            : await fixture.Tools.FindSymbolDefinition(name, filePath: fixture.SourcePath, line: line);

        if (references)
        {
            var expected = withLine ? "Found 1 usages for 'Work'" : "No usages found for `Run`";
            Assert.Contains(expected, result, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"Found 1 declaration entry matching `{name}`", result, StringComparison.Ordinal);
            var (declarationLine, _) = fixture.Position(withLine ? "Work(int value)" : "Run()");
            Assert.Contains($"  Line: {declarationLine}", result, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(false, 6, null)]
    [InlineData(false, null, 25)]
    [InlineData(true, null, null)]
    [InlineData(true, 6, null)]
    [InlineData(true, null, 25)]
    public async Task Missing_name_requires_both_coordinates(bool references, int? line, int? column)
    {
        var tools = new NavigationTools(SolutionManagerTestFactory.Create(), NullLogger<NavigationTools>.Instance);
        var result = references
            ? await tools.FindSymbolReferences(filePath: "Sample.cs", line: line, column: column)
            : await tools.FindSymbolDefinition(filePath: "Sample.cs", line: line, column: column);

        Assert.Contains("provide `symbolName`", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Source_name_miss_points_to_bound_metadata_references_without_choosing_another_declaration()
    {
        await using var fixture = await Fixture.CreateAsync();
        var tools = fixture.Tools;
        var mismatch = await tools.FindUsages("Missing.Widget");
        Assert.Contains("Did not fall back", mismatch, StringComparison.Ordinal);
        Assert.Contains("`Demo.Widget`", mismatch, StringComparison.Ordinal);

        foreach (var miss in new[]
        {
            mismatch,
            await tools.FindUsages("System.String"),
            await tools.FindSymbolReferences("String"),
            await tools.FindSymbolDefinition("System.String"),
            await tools.FindImplementations("System.String"),
        })
        {
            Assert.Contains("source declarations only", miss, StringComparison.Ordinal);
            Assert.Contains("search_code", miss, StringComparison.Ordinal);
            Assert.Contains("metadata", miss, StringComparison.Ordinal);
            Assert.Contains("`find_symbol_references` with `filePath`, `line` and `column`", miss, StringComparison.Ordinal);
            Assert.DoesNotContain("declaration group(s)", miss, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Definition_miss_suggests_substrings_and_initials_with_one_linked_location()
    {
        await using var fixture = await Fixture.CreateAsync(
            additionalSource: """
                namespace Demo;
                public interface ICliProgressReporter { }
                """,
            linkAdditionalSource: true);

        foreach (var query in new[] { "ProgressRep", "pRoGrEsSrEp", "ICPR", "cpr" })
        {
            var result = await fixture.Tools.FindSymbolDefinition(query);
            Assert.Contains($"Symbol `{query}` was not found", result, StringComparison.Ordinal);
            Assert.Contains("Suggestions only (no exact match)", result, StringComparison.Ordinal);
            Assert.DoesNotContain("declaration entry matching", result, StringComparison.Ordinal);
            var row = Assert.Single(result.Split('\n'), line => line.StartsWith("- ", StringComparison.Ordinal));
            Assert.Contains("Type (Interface) `Demo.ICliProgressReporter` | Projects: App, Linked", row, StringComparison.Ordinal);
            Assert.Contains("Implementations.cs:2`", row, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Definition_suggestions_filter_kind_and_rank_distinct_names_before_capping()
    {
        await using var fixture = await Fixture.CreateAsync(additionalSource: """
            namespace Demo;
            public class Pulse { }
            public class Pulses
            {
                public int PulseCount { get; set; }
                public void OnPulse() { }
                public void PulseB() { }
                public void PulseA(int x) { }
                public void PulseA() { }
                public void GetPulse() { }
                public void PulseNow() { }
                public void SetPulse() { }
            }
            """);

        var exact = await fixture.Tools.FindSymbolDefinition("pulse");
        Assert.Contains("Full name: Demo.Pulse", exact, StringComparison.Ordinal);
        Assert.DoesNotContain("Suggestions", exact, StringComparison.Ordinal);

        var expected = new[] { "PulseA", "PulseB", "PulseNow", "OnPulse", "GetPulse" };
        foreach (var limit in new[] { 1, 2, 50 })
        {
            var result = await fixture.Tools.FindSymbolDefinition("Pulse", symbolKind: "method", maxResults: limit);
            Assert.Contains("no matching method declarations", result, StringComparison.Ordinal);
            Assert.DoesNotContain("overflowCursor", result, StringComparison.Ordinal);
            var rows = result.Split('\n').Where(line => line.StartsWith("- ", StringComparison.Ordinal));
            Assert.Equal(expected.Take(limit).Select(name => $"Demo.Pulses.{name}"), rows.Select(row => row.Split('`')[1]));
        }
    }

    [Fact]
    public async Task Definition_suggestions_are_exclusive_to_simple_name_misses()
    {
        await using var fixture = await Fixture.CreateAsync();
        var tools = fixture.Tools;
        var (line, column) = fixture.Position("Widget");
        var exact = await tools.FindSymbolDefinition("Widget", maxResults: 1);
        var cursor = exact.Split('`').Single(part => Guid.TryParseExact(part, "N", out _));
        var qualified = await tools.FindSymbolDefinition("Demo.Wid");
        Assert.Contains("No declaration matches FQN", qualified, StringComparison.Ordinal);
        Assert.Contains("`get_decompiled_class_skeleton` with `fullTypeName`", qualified, StringComparison.Ordinal);
        Assert.Contains("`enable_tool_group` with group `decompile`", qualified, StringComparison.Ordinal);

        const string retryHint = "Retry with a distinctive part of the name";
        foreach (var query in new[] { "Wi", "NoSuchDeclaration" })
        {
            var empty = await tools.FindSymbolDefinition(query);
            Assert.Contains(retryHint, empty, StringComparison.Ordinal);
            Assert.Contains("at least 3 characters", empty, StringComparison.Ordinal);
            Assert.DoesNotContain("Suggestions", empty, StringComparison.Ordinal);
        }

        foreach (var result in new[]
        {
            exact,
            qualified,
            await tools.FindSymbolDefinition("global::Wid"),
            await tools.FindSymbolDefinition("Wid", fixture.SourcePath),
            await tools.FindSymbolDefinition("Wid", fixture.SourcePath, line, column),
            await tools.FindSymbolDefinition("Wid", overflowCursor: cursor),
            await tools.FindSymbolDefinition("Demo.Widget", symbolKind: "property"),
            await tools.FindSymbolReferences("Wid"),
            await tools.FindUsages("Wid"),
            await tools.FindImplementations("Wid"),
        })
        {
            Assert.DoesNotContain("Suggestions", result, StringComparison.Ordinal);
            Assert.DoesNotContain(retryHint, result, StringComparison.Ordinal);
        }

        var suggestions = await tools.FindSymbolDefinition("Wid");
        Assert.Contains("Suggestions only", suggestions, StringComparison.Ordinal);
        Assert.DoesNotContain(retryHint, suggestions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_file_in_loaded_workspace_does_not_prompt_another_load()
    {
        await using var fixture = await Fixture.CreateAsync();
        var missing = Path.ChangeExtension(fixture.SourcePath, ".missing.cs");

        var references = await fixture.Tools.FindSymbolReferences(filePath: missing, line: 1, column: 1);
        var calls = await fixture.Tools.GetCallGraph(missing, "Widget", "Run");

        Assert.Contains(missing, references, StringComparison.Ordinal);
        Assert.Contains(missing, calls, StringComparison.Ordinal);
        Assert.DoesNotContain("load_workspace", references, StringComparison.Ordinal);
        Assert.DoesNotContain("load_workspace", calls, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_coordinates_without_file_are_rejected(bool references)
    {
        var tools = new NavigationTools(SolutionManagerTestFactory.Create(), NullLogger<NavigationTools>.Instance);
        var result = references
            ? await tools.FindSymbolReferences(line: 1, column: 1)
            : await tools.FindSymbolDefinition(line: 1, column: 1);

        Assert.Contains("`filePath` with both `line` and `column`", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_coordinates_without_name_still_validate_position(bool references)
    {
        await using var fixture = await Fixture.CreateAsync();
        var result = references
            ? await fixture.Tools.FindSymbolReferences(filePath: fixture.SourcePath, line: 999, column: 1)
            : await fixture.Tools.FindSymbolDefinition(filePath: fixture.SourcePath, line: 999, column: 1);

        Assert.Contains("past the end of the file", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("name", null)]
    [InlineData("name", false)]
    [InlineData("name", true)]
    [InlineData("file", true)]
    [InlineData("position", true)]
    public async Task Definition_preview_uses_each_partial_location_and_survives_overflow(string mode, bool? preview)
    {
        await using var fixture = await Fixture.CreateAsync();
        var (line, column) = fixture.Position("Widget");
        var result = await fixture.Tools.FindSymbolDefinition(
            symbolName: mode == "position" ? null : "Widget",
            filePath: mode == "name" ? null : fixture.SourcePath,
            line: mode == "position" ? line : null,
            column: mode == "position" ? column : null,
            maxResults: 1,
            preview: preview);

        Assert.Contains("Full name: Demo.Widget", result, StringComparison.Ordinal);
        Assert.Equal(preview == true, result.Contains("Source:", StringComparison.Ordinal));
        if (preview == true)
        {
            Assert.Contains("public partial class Widget", result, StringComparison.Ordinal);
        }

        var cursor = result.Split('`').Single(part => Guid.TryParseExact(part, "N", out _));
        var tail = await fixture.Tools.FindSymbolDefinition(overflowCursor: cursor);
        Assert.Contains("Full name: Demo.Widget", tail, StringComparison.Ordinal);
        Assert.Equal(preview == true, tail.Contains("Source:", StringComparison.Ordinal));
        if (preview == true)
        {
            Assert.Contains("public partial class Widget { public int Count; }", result + tail, StringComparison.Ordinal);
            Assert.Contains("Source: `public partial class Widget`", result + tail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Definition_kind_filter_distinguishes_the_type_from_a_property()
    {
        await using var fixture = await Fixture.CreateAsync(additionalSource: """
            namespace Demo;
            public class State { }
            public class Configuration { public State State { get; set; } }
            """);

        var all = await fixture.Tools.FindSymbolDefinition("State");
        Assert.Contains("Kind: Type (Class)", all, StringComparison.Ordinal);
        Assert.Contains("Kind: Property", all, StringComparison.Ordinal);
        Assert.Contains("Use `symbolKind`", all, StringComparison.Ordinal);
        Assert.Contains("Projects: App", all, StringComparison.Ordinal);

        var type = await fixture.Tools.FindSymbolDefinition("State", symbolKind: "TYPE");
        Assert.Contains("Full name: Demo.State", type, StringComparison.Ordinal);
        Assert.DoesNotContain("Use `symbolKind`", type, StringComparison.Ordinal);
        Assert.DoesNotContain("Kind: Property", type, StringComparison.Ordinal);

        var property = await fixture.Tools.FindSymbolDefinition("State", symbolKind: "property");
        Assert.Contains("Full name: Demo.Configuration.State", property, StringComparison.Ordinal);
        Assert.DoesNotContain("Kind: Type", property, StringComparison.Ordinal);

        var missing = await fixture.Tools.FindSymbolDefinition("State", symbolKind: "event");
        Assert.Contains("no matching event declarations", missing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unsupported_interface_kind_suggests_type_without_reporting_a_scope_conflict()
    {
        var tools = new NavigationTools(SolutionManagerTestFactory.Create(), NullLogger<NavigationTools>.Instance);
        var result = await tools.FindSymbolDefinition("IWidget", symbolKind: "interface");
        Assert.Contains("interface", result);
        Assert.Contains("symbolKind=type", result);
        Assert.DoesNotContain("filePath", result);
    }

    [Theory]
    [InlineData("invalid", null)]
    [InlineData("property", "Sample.cs")]
    public async Task Definition_kind_validation_precedes_workspace_access(string kind, string? file)
    {
        var tools = new NavigationTools(SolutionManagerTestFactory.Create(), NullLogger<NavigationTools>.Instance);

        var result = await tools.FindSymbolDefinition("State", filePath: file, symbolKind: kind);

        Assert.Contains("Error: `symbolKind`", result, StringComparison.Ordinal);
        Assert.Contains("type, method, property, field or event", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Linked_declarations_are_grouped_before_paging_without_merging_overloads()
    {
        await using var fixture = await Fixture.CreateAsync(
            additionalSource: """
                namespace Demo;
                public class Shared
                {
                    public void Act(int x) { } public void Act() { }
                }
                """,
            linkAdditionalSource: true);

        var result = await fixture.Tools.FindSymbolDefinition("Act", symbolKind: "method", maxResults: 1);
        Assert.Contains("Found 2 declaration entries matching `Act` (4 Roslyn symbol(s))", result, StringComparison.Ordinal);
        Assert.Contains("Showing 1 of 2 location(s)", result, StringComparison.Ordinal);
        Assert.Contains("Projects: App, Linked", result, StringComparison.Ordinal);
        var cursor = result.Split('`').Single(part => Guid.TryParseExact(part, "N", out _));
        var tail = await fixture.Tools.FindSymbolDefinition(overflowCursor: cursor);
        Assert.Contains("Projects: App, Linked", tail, StringComparison.Ordinal);
        Assert.Contains("Act(int x)", result + tail, StringComparison.Ordinal);
        Assert.Contains("Act()", result + tail, StringComparison.Ordinal);
    }

    [Fact]
    public void Definition_preview_truncates_and_escapes_source_text()
    {
        var tree = CSharpSyntaxTree.ParseText("class Widget {}", path: "Sample.cs");
        var compilation = CSharpCompilation.Create("Preview", new[] { tree });
        var symbol = compilation.GetTypeByMetadataName("Widget");
        Assert.NotNull(symbol);

        var result = DefinitionLocationFormatter.FormatLocation(symbol, symbol.Locations.Single(), "`" + new string('x', 500));

        Assert.Contains("Source: `'" + new string('x', 399) + "…`", result, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 400), result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Definition_preview_inherits_config_and_explicit_false_wins()
    {
        await using var fixture = await Fixture.CreateAsync(configPreview: true);

        var configured = await fixture.Tools.FindSymbolDefinition("Run");
        var disabled = await fixture.Tools.FindSymbolDefinition("Run", preview: false);

        Assert.Contains("Source:", configured, StringComparison.Ordinal);
        Assert.DoesNotContain("Source:", disabled, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Implementations_group_linked_bases_and_relations_before_paging()
    {
        await using var fixture = await Fixture.CreateAsync(
            additionalSource: """
                namespace Demo;
                public interface IBase { }
                public interface IChild : IBase { }
                public class Route : IChild { }
                """,
            linkAdditionalSource: true);

        var direct = await fixture.Tools.FindImplementations("IBase", transitive: false);
        Assert.Contains("`global::Demo.IBase` | Projects: App, Linked", direct, StringComparison.Ordinal);
        Assert.Contains("Found **1** type(s)", direct, StringComparison.Ordinal);
        Assert.Contains("1. `IChild` (derived interface) | Projects: App, Linked", direct, StringComparison.Ordinal);
        Assert.DoesNotContain("Route", direct, StringComparison.Ordinal);

        var firstPage = await fixture.Tools.FindImplementations("Demo.IBase", maxResults: 1, preview: true);
        Assert.Contains("Found **2** type(s)", firstPage, StringComparison.Ordinal);
        Assert.Contains("Showing 1 of 2 type(s)", firstPage, StringComparison.Ordinal);
        Assert.Contains("public interface IChild : IBase", firstPage, StringComparison.Ordinal);
        var cursor = firstPage.Split('`').Single(part => Guid.TryParseExact(part, "N", out _));
        var tail = await fixture.Tools.FindImplementations("Demo.IBase", overflowCursor: cursor);
        Assert.Contains("2. `Route` (class implementation) | Projects: App, Linked", tail, StringComparison.Ordinal);
        Assert.Contains("public class Route : IChild", tail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Implementations_distinguish_direct_and_transitive_diamond_relations()
    {
        await using var fixture = await Fixture.CreateAsync(additionalSource: """
            namespace Demo;
            public interface IRoot { }
            public interface ILeft : IRoot { }
            public interface IRight : IRoot { }
            public interface ILeaf : ILeft, IRight { }
            public struct Value : IRoot { }
            public class Route : ILeaf { }
            """);

        var direct = await fixture.Tools.FindImplementations("IRoot", transitive: false);
        Assert.Contains("Found **3** type(s)", direct, StringComparison.Ordinal);
        Assert.Contains("`ILeft` (derived interface)", direct, StringComparison.Ordinal);
        Assert.Contains("`IRight` (derived interface)", direct, StringComparison.Ordinal);
        Assert.Contains("`Value` (struct implementation)", direct, StringComparison.Ordinal);
        Assert.DoesNotContain("`ILeaf`", direct, StringComparison.Ordinal);
        Assert.DoesNotContain("`Route`", direct, StringComparison.Ordinal);

        var transitive = await fixture.Tools.FindImplementations("IRoot", transitive: true);
        Assert.Contains("Found **5** type(s)", transitive, StringComparison.Ordinal);
        Assert.Contains("`ILeaf` (derived interface)", transitive, StringComparison.Ordinal);
        Assert.Contains("`Route` (class implementation)", transitive, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Implementations_count_shared_class_once_and_keep_both_relations_in_overflow()
    {
        await using var fixture = await Fixture.CreateAsync(additionalSource: """
            namespace Demo;

            public interface IProvider { }
            public interface IProvider<out T> : IProvider { }
            public class Provider : IProvider<string> { }
            """);

        var firstPage = await fixture.Tools.FindImplementations("IProvider", maxResults: 4);
        Assert.Contains("Found **2** matching base type(s), **2** unique related type(s).", firstPage, StringComparison.Ordinal);
        Assert.Contains("### `Demo.IProvider` (interface)", firstPage, StringComparison.Ordinal);
        Assert.Contains("### `Demo.IProvider<T>` (interface)", firstPage, StringComparison.Ordinal);
        Assert.Contains("Showing 4 of 5 line(s)", firstPage, StringComparison.Ordinal);
        Assert.Contains("1. `IProvider<T>` (derived interface)", firstPage, StringComparison.Ordinal);
        Assert.Contains("2. `Provider` (class implementation)", firstPage, StringComparison.Ordinal);

        var cursor = firstPage.Split('`').Single(part => Guid.TryParseExact(part, "N", out _));
        var tail = await fixture.Tools.FindImplementations("IProvider", overflowCursor: cursor);
        Assert.Contains("1. `Provider`", tail, StringComparison.Ordinal);

        var direct = await fixture.Tools.FindImplementations("Demo.IProvider", transitive: false);
        Assert.Contains("**Base symbol:** `IProvider` (interface)", direct, StringComparison.Ordinal);
        Assert.Contains("1. `IProvider<T>` (derived interface)", direct, StringComparison.Ordinal);
        Assert.DoesNotContain("`Provider`", direct, StringComparison.Ordinal);
        Assert.DoesNotContain("matching base type(s)", direct, StringComparison.Ordinal);

        var generic = await fixture.Tools.FindImplementations("Demo.IProvider<T>", transitive: false);
        Assert.Contains("`global::Demo.IProvider<T>`", generic, StringComparison.Ordinal);
        Assert.Contains("1. `Provider`", generic, StringComparison.Ordinal);
        Assert.DoesNotContain("matching base type(s)", generic, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Implementations_qualified_names_round_trip_for_nested_and_global_bases()
    {
        await using var fixture = await Fixture.CreateAsync(additionalSource: """
            public interface IItem { }
            public interface IItem<T> { }
            public class GlobalItem : IItem { }
            public class GlobalGenericItem : IItem<string> { }

            namespace Demo
            {
                public class Box<TOuter>
                {
                    public interface IItem { }
                    public interface IItem<TFirst, TSecond> { }
                }

                public class Alternate<T>
                {
                    public interface IItem { }
                }

                public class Alternate<T, U>
                {
                    public interface IItem<TItem> { }
                }

                public class NonGenericNestedItem : Box<string>.IItem { }
                public class NestedItem : Box<string>.IItem<int, long> { }
                public interface @event<T> { }
                public class EventItem : @event<string> { }
            }
            """);

        var shortName = await fixture.Tools.FindImplementations("IItem");
        Assert.Contains("### `global::IItem`", shortName, StringComparison.Ordinal);
        Assert.Contains("### `global::IItem<T>`", shortName, StringComparison.Ordinal);
        Assert.Contains("### `Demo.Box<TOuter>.IItem`", shortName, StringComparison.Ordinal);
        Assert.Contains("### `Demo.Box<TOuter>.IItem<TFirst, TSecond>`", shortName, StringComparison.Ordinal);

        var global = await fixture.Tools.FindImplementations("global::IItem");
        Assert.Contains("1. `GlobalItem`", global, StringComparison.Ordinal);
        Assert.DoesNotContain("GlobalGenericItem", global, StringComparison.Ordinal);

        var globalGeneric = await fixture.Tools.FindImplementations("global::IItem<T>");
        Assert.Contains("1. `GlobalGenericItem`", globalGeneric, StringComparison.Ordinal);

        var nested = await fixture.Tools.FindImplementations("Demo.Box<TOuter>.IItem<TFirst, TSecond>");
        Assert.Contains("1. `NestedItem`", nested, StringComparison.Ordinal);
        Assert.DoesNotContain("matching base type(s)", nested, StringComparison.Ordinal);

        var nonGenericNested = await fixture.Tools.FindImplementations("Demo.Box<TOuter>.IItem");
        Assert.Contains("1. `NonGenericNestedItem`", nonGenericNested, StringComparison.Ordinal);

        var legacy = await fixture.Tools.FindImplementations("Demo.Box.IItem");
        Assert.Contains("1. `NonGenericNestedItem`", legacy, StringComparison.Ordinal);
        Assert.DoesNotContain("1. `NestedItem`", legacy, StringComparison.Ordinal);

        var ambiguousContainer = await fixture.Tools.FindImplementations("Demo.Alternate.IItem");
        Assert.Contains("No declaration matches FQN `Demo.Alternate.IItem`.", ambiguousContainer, StringComparison.Ordinal);
        Assert.Contains("  - `Demo.Alternate<T>.IItem`", ambiguousContainer, StringComparison.Ordinal);
        Assert.Contains("  - `Demo.Alternate<T, U>.IItem<TItem>`", ambiguousContainer, StringComparison.Ordinal);

        var escaped = await fixture.Tools.FindImplementations("Demo.@event<T>");
        Assert.Contains("1. `EventItem`", escaped, StringComparison.Ordinal);

        var legacyEscaped = await fixture.Tools.FindImplementations("Demo.event");
        Assert.Contains("1. `EventItem`", legacyEscaped, StringComparison.Ordinal);

        var miss = await fixture.Tools.FindImplementations("Demo.IItem<T>");
        Assert.Contains("No declaration matches FQN `Demo.IItem<T>`.", miss, StringComparison.Ordinal);
        Assert.Contains("  - `global::IItem<T>`", miss, StringComparison.Ordinal);
        Assert.Contains("  - `Demo.Box<TOuter>.IItem<TFirst, TSecond>`", miss, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generic_source_types_use_the_same_arity_in_each_name_search()
    {
        await using var fixture = await Fixture.CreateAsync(additionalSource: """
            namespace Demo;
            public interface IFilter { }
            public interface IFilter<TValue> { }
            public interface IFilter<TKey, TValue> { }
            public class Single : IFilter<string> { }
            public class Pair : IFilter<int, string> { }
            """);

        var tools = fixture.Tools;
        foreach (var name in new[] { "ifilter<T>", "IFilter`1", "Demo.IFilter<T>", "global::Demo.IFilter`1" })
        {
            var definition = await tools.FindSymbolDefinition(name, symbolKind: "type", preview: true);
            Assert.Contains("interface IFilter<TValue>", definition);
            Assert.DoesNotContain("interface IFilter<TKey", definition);
            Assert.DoesNotContain("interface IFilter {", definition);
            var implementations = await tools.FindImplementations(name);
            Assert.Contains("1. `Single`", implementations);
            Assert.DoesNotContain("`Pair`", implementations);
        }

        Assert.Contains("class Pair", await tools.FindUsages("Demo.IFilter<T, U>", preview: true));
        Assert.Contains("class Pair", await tools.FindSymbolReferences("IFilter`2", preview: true));
        Assert.Contains("No declaration matches FQN", await tools.FindSymbolDefinition("demo.IFilter`1"));
        Assert.Contains("No declaration matches FQN", await tools.FindImplementations("Wrong.IFilter<T>"));
        foreach (var invalid in new[] { "IFilter`0", "IFilter`", "IFilter<T", "IFilter<List<T>>", "IFilter`1[T]" })
        {
            Assert.Contains("IFilter<T> or IFilter`1", await tools.FindSymbolDefinition(invalid));
            Assert.Contains("IFilter<T> or IFilter`1", await tools.FindImplementations(invalid));
        }
    }

    [Fact]
    public async Task Virtual_cascades_are_deduplicated_before_counting_and_paging()
    {
        await using var fixture = await Fixture.CreateAsync(additionalSource: """
            namespace Demo;
            public class Parent { public virtual void Apply() { } public void Apply(int value) { } }
            public class A : Parent { public override void Apply() { } }
            public class B : Parent { public override void Apply() { } }
            public class Other
            {
                public void Apply() { }
                public void Call(Parent parent, A child)
                {
                    parent.Apply();
                    child.Apply();
                    parent.Apply(1);
                    Apply();
                }
            }
            """);
        var tools = fixture.Tools;
        var first = await tools.FindUsages("Apply", maxResults: 1, preview: true);
        Assert.Contains("Found **4** declaration group(s), **4** location(s)", first);
        Assert.Contains("`Demo.Parent.Apply` (method, 2 overloads", first);
        Assert.Contains("`Demo.B.Apply`", first);
        Assert.Contains("Showing 1 of 4 location(s)", first);
        var cursor = first.Split('`').Single(part => Guid.TryParseExact(part, "N", out _));
        var all = first + Environment.NewLine + await tools.FindUsages(overflowCursor: cursor);
        Assert.Equal(4, all.Split("Implementations.cs:").Length - 1);
        Assert.Contains("parent.Apply();", all);
        Assert.Contains("child.Apply();", all);
        Assert.Contains("parent.Apply(1);", all);
        Assert.Contains("`Demo.Other.Apply`", all);
        Assert.Contains("**4** location(s)", await tools.FindSymbolReferences("Apply"));
        var specific = await tools.FindUsages("Demo.A.Apply", preview: true);
        Assert.Contains("parent.Apply();", specific);
        Assert.DoesNotContain("parent.Apply(1);", specific);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string SourcePath => Path.Combine(_root, "Sample.cs");

        public NavigationTools Tools { get; }

        private Fixture(string root, SolutionManager manager)
        {
            _root = root;
            _manager = manager;
            Tools = new NavigationTools(manager, NullLogger<NavigationTools>.Instance);
        }

        public static async Task<Fixture> CreateAsync(
            bool configPreview = false,
            string? additionalSource = null,
            bool linkAdditionalSource = false)
        {
            MsBuildBootstrapper.Register();
            var root = Path.Combine(Path.GetTempPath(), "NavigationTools-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var projectPath = Path.Combine(root, "App.csproj");
            var reference = linkAdditionalSource ? """<ItemGroup><ProjectReference Include="Linked/Linked.csproj" /></ItemGroup>""" : "";
            File.WriteAllText(projectPath, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  {reference}
                </Project>
                """);
            if (linkAdditionalSource)
            {
                var linked = Directory.CreateDirectory(Path.Combine(root, "Linked"));
                File.WriteAllText(Path.Combine(linked.FullName, "Linked.csproj"), """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                      <ItemGroup><Compile Include="../Implementations.cs" Link="Shared.cs" /></ItemGroup>
                    </Project>
                    """);
            }
            File.WriteAllText(Path.Combine(root, "Sample.cs"), Source);
            File.WriteAllText(Path.Combine(root, "Other.cs"), "namespace Demo; public partial class Widget { public int Count; }");
            if (additionalSource is not null)
            {
                File.WriteAllText(Path.Combine(root, "Implementations.cs"), additionalSource);
            }
            File.WriteAllText(Path.Combine(root, RoslynMcpFileSettings.FileName), configPreview ? "{\"preview\":true}" : "{}");
            var settings = RoslynMcpFileSettings.LoadFromDirectories(null, root);
            var manager = SolutionManagerTestFactory.Create(settings);
            var fixture = new Fixture(root, manager);
            try
            {
                var load = await manager.LoadAndPrepareAsync(projectPath, false, CancellationToken.None);
                Assert.NotNull(load.Solution);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public (int Line, int Column) Position(string needle)
        {
            var offset = Source.IndexOf(needle, StringComparison.Ordinal);
            Assert.True(offset >= 0);
            var position = SourceText.From(Source).Lines.GetLinePosition(offset);
            return (position.Line + 1, position.Character + 1);
        }

        public async ValueTask DisposeAsync()
        {
            await _manager.ClearWorkspaceAsync();
            Directory.Delete(_root, recursive: true);
        }

        private const string Source = """
            namespace Demo;
            public partial class Widget
            {
                public void Work(int value) { }
                public void Work(string value) { }
                public void Run() { Work(1); }
            }
            """;

        private readonly string _root;
        private readonly SolutionManager _manager;
    }
}
