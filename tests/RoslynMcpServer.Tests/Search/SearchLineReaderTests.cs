using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Services;
using RoslynMcpServer.Tools;
using Xunit;
using Xunit.Abstractions;

namespace RoslynMcpServer.Tests.Search;

public sealed class SearchLineReaderTests(ITestOutputHelper output) : IDisposable
{
    [Theory]
    [InlineData("")]
    [InlineData("\r")]
    [InlineData("\n\n")]
    [InlineData("one\rtwo\r\nthree\nfour")]
    [InlineData("\r\n\r\r\n\nlast\r\n")]
    [InlineData("αβγ\n東京\r\n🐚\rÅ\t  ")]
    public void Line_boundaries_match_ReadLine(string text)
    {
        using var source = new StringReader(text);
        using var reader = new SearchLineReader(source, static () => false);
        using var reference = new StringReader(text);
        while (reference.ReadLine() is { } expected)
        {
            Assert.True(reader.TryReadLine(out var line));
            Assert.Equal(expected, line.ToString());
        }

        Assert.False(reader.TryReadLine(out _));
    }

    [Theory]
    [InlineData(65001)]
    [InlineData(1200)]
    [InlineData(1201)]
    [InlineData(12000)]
    [InlineData(12001)]
    public async Task Bom_long_lines_and_unicode_preserve_regex_and_literal_results(int codePage)
    {
        var path = Path.Combine(_directory.FullName, "Unicode.cs");
        var first = new string('a', SearchLineReader.BufferSize - 1);
        var last = new string('ß', SearchLineReader.BufferSize * 16) + " 🌍 Élan\t  ";
        File.WriteAllText(path, $"{first}\r\n\r\n東京\r{last}", Encoding.GetEncoding(codePage));
        var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());

        var regex = await tools.SearchCode(@"^$|^東京$|🌍 élan\s+$", _directory.FullName, useRegex: true);
        var literal = await tools.SearchCode("élan", _directory.FullName);
        var empty = await tools.SearchCode("^$", _directory.FullName, useRegex: true);

        Assert.Contains("Found 3 match(es)", regex);
        Assert.Contains($"{path}:2 | {Environment.NewLine}{path}:3 | 東京", regex);
        Assert.EndsWith($"{path}:4 | {last}", regex);
        Assert.EndsWith($"{path}:4 | {last}", literal);
        Assert.EndsWith($"{path}:2 | ", empty);
    }

    [Fact]
    public void Split_CRLF_and_long_lines_survive_buffer_boundaries_and_growth()
    {
        var first = new string('a', SearchLineReader.BufferSize - 1);
        var last = new string('b', SearchLineReader.BufferSize * 10);
        using var source = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes($"{first}\r\n{last}\n")));
        using var reader = new SearchLineReader(source, static () => false);

        Assert.True(reader.TryReadLine(out var line));
        Assert.Equal(first, line.ToString());
        Assert.True(reader.TryReadLine(out line));
        Assert.Equal(last, line.ToString());
        Assert.False(reader.TryReadLine(out _));
    }

    [Fact]
    public void An_unterminated_line_can_be_stopped_between_reads()
    {
        using var source = new StringReader(new string('x', SearchLineReader.BufferSize * 8));
        var checks = 0;
        using var reader = new SearchLineReader(source, () => ++checks == 3);

        Assert.False(reader.TryReadLine(out _));
        Assert.Equal(3, checks);
        Assert.Equal((int)'x', source.Peek());
    }

    [Theory]
    [InlineData("missing-value", 0)]
    [InlineData("target", 20)]
    public void Compare_allocated_bytes_with_File_ReadLines(string pattern, int expected)
    {
        var path = Path.Combine(_directory.FullName, "Lines.cs");
        File.WriteAllLines(
            path,
            Enumerable.Range(1, 20000)
                .Select(i => i % 1000 == 0 ? "// TARGET" : "    private readonly string _example = string.Empty;"));

        // Warm the reader, array pool and formatting paths first. Allocation counts are observations,
        // not portable thresholds. Compare the same formatted result lines on both paths.
        _ = ReadLines(path, pattern);
        _ = ReadBuffered(path, pattern);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var reference = ReadLines(path, pattern);
        var middle = GC.GetAllocatedBytesForCurrentThread();
        var actual = ReadBuffered(path, pattern);
        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(expected, reference.Count);
        Assert.Equal(reference, actual);
        output.WriteLine($"matches={expected} File.ReadLines={middle - before} SearchLineReader={after - middle} bytes");
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private static List<string> ReadLines(string path, string pattern)
    {
        var matches = new List<string>();
        var number = 0;
        foreach (var line in File.ReadLines(path))
        {
            number++;
            if (line.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add($"{path}:{number} | {line}");
            }
        }

        return matches;
    }

    private static List<string> ReadBuffered(string path, string pattern)
    {
        var matches = new List<string>();
        using var source = new StreamReader(path);
        using var reader = new SearchLineReader(source, static () => false);
        var number = 0;
        while (reader.TryReadLine(out var line))
        {
            number++;
            if (line.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add($"{path}:{number} | {line}");
            }
        }

        return matches;
    }

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("SearchLines-");
}
