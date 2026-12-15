using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Diagnostics.UsageStatistics.Models;
using RoslynMcpServer.Tests.Support;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Utility;

public sealed class FileContentPreviewTests
{
    [Fact]
    public async Task LongSingleLineStopsNearTheCharacterBudget()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('x', 1_000_000));
        using var stream = new CountingStream(bytes);
        using var reader = new StreamReader(stream);

        var result = await FileContentPreview.ReadAsync(reader, CancellationToken.None);

        Assert.True(result.IsTruncated);
        Assert.Equal(new string('x', 32_000), result.Content);
        Assert.InRange(stream.BytesRead, 32_001, 32_000 + 2_048);
    }

    [Fact]
    public async Task ManyLinesStopNearTheLineBudgetAndReturnTheFirstHundred()
    {
        const string line = "line\r\n";
        var bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(line, 25_000)));
        using var stream = new CountingStream(bytes);
        using var reader = new StreamReader(stream);

        var result = await FileContentPreview.ReadAsync(reader, CancellationToken.None);

        Assert.True(result.IsTruncated);
        Assert.Equal(string.Join("\r\n", Enumerable.Repeat("line", 100)), result.Content);
        Assert.InRange(stream.BytesRead, 500 * line.Length + 1, 500 * line.Length + 2_048);
    }

    [Theory]
    [InlineData(31_999, false)]
    [InlineData(32_000, false)]
    [InlineData(32_001, true)]
    public async Task CharacterLimitDistinguishesExactFitFromTruncation(int length, bool isTruncated)
    {
        var source = new string('x', length);
        using var reader = new StringReader(source);

        var result = await FileContentPreview.ReadAsync(reader, CancellationToken.None);

        Assert.Equal(source[..Math.Min(length, 32_000)], result.Content);
        Assert.Equal(isTruncated, result.IsTruncated);
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\U0001F332")]
    public async Task CharacterLimitDoesNotSplitATwoCharacterSequence(string sequence)
    {
        var prefix = new string('x', 31_999);
        using var reader = new StringReader(prefix + sequence + "tail");

        var result = await FileContentPreview.ReadAsync(reader, CancellationToken.None);

        Assert.Equal(prefix, result.Content);
        Assert.True(result.IsTruncated);
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\r")]
    public async Task LineLimitPreservesExactlyFiveHundredLines(string lineEnding)
    {
        var firstLine = new string('x', 1_023);
        var shortLine = "line" + lineEnding;
        var source = firstLine + lineEnding + string.Concat(Enumerable.Repeat(shortLine, 499));
        using var exactReader = new StringReader(source);
        using var longerReader = new StringReader(source + "next line");

        var exact = await FileContentPreview.ReadAsync(exactReader, CancellationToken.None);
        var longer = await FileContentPreview.ReadAsync(longerReader, CancellationToken.None);

        Assert.Equal(source, exact.Content);
        Assert.False(exact.IsTruncated);
        Assert.Equal(firstLine + lineEnding + string.Join(lineEnding, Enumerable.Repeat("line", 99)), longer.Content);
        Assert.True(longer.IsTruncated);
    }

    [Theory]
    [InlineData(65001)]
    [InlineData(1200)]
    [InlineData(1201)]
    [InlineData(12000)]
    public async Task SmallFilesPreserveDecodedTextIncludingMixedLineEndings(int codePage)
    {
        const string source = "\t\u03b1\r\nsecond\rthird\n\U0001F332";
        var encoding = Encoding.GetEncoding(codePage);
        var preamble = encoding.GetPreamble();
        Assert.NotEmpty(preamble);
        using var stream = new MemoryStream([.. preamble, .. encoding.GetBytes(source)]);
        using var reader = new StreamReader(stream);

        var result = await FileContentPreview.ReadAsync(reader, CancellationToken.None);

        Assert.Equal(source, result.Content);
        Assert.False(result.IsTruncated);
    }

    [Fact]
    public async Task CancelsPendingRead()
    {
        using var reader = new PendingReader();
        using var cancellation = new CancellationTokenSource();
        var timeout = TimeSpan.FromSeconds(5);

        var read = FileContentPreview.ReadAsync(reader, cancellation.Token);
        await reader.Entered.WaitAsync(timeout);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(timeout));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolRepliesWithBoundedPreviewAndTruncationMarker(bool singleLine)
    {
        var source = singleLine
            ? new string('x', 100_000)
            : string.Concat(Enumerable.Repeat("line\r\n", 600));
        var expectedPrefix = singleLine
            ? new string('x', 32_000)
            : string.Join("\r\n", Enumerable.Repeat("line", 100));

        var (reply, unsuccessful) = await ReadThroughToolAsync(source);
        var shown = singleLine ? "lines 1-1 (last line partial)" : "lines 1-100.";
        var restart = singleLine ? "startLine=1`" : "startLine=101`";
        Assert.StartsWith("[!] File content truncated.", reply, StringComparison.Ordinal);
        Assert.Contains(shown, reply, StringComparison.Ordinal);
        Assert.Contains(restart, reply, StringComparison.Ordinal);
        Assert.EndsWith(Environment.NewLine + Environment.NewLine + expectedPrefix, reply, StringComparison.Ordinal);
        Assert.InRange(reply.Length, expectedPrefix.Length + 1, expectedPrefix.Length + 200);
        Assert.Contains("`read_file_range`", reply, StringComparison.Ordinal);
        Assert.False(unsuccessful);
    }

    [Theory]
    [InlineData("\r\n", 31_999)]
    [InlineData("\r\n", 31_998)]
    [InlineData("\n", 32_000)]
    [InlineData("\r", 31_999)]
    public async Task Character_limit_at_a_line_break_resumes_on_the_next_line(string ending, int length)
    {
        var source = new string('x', length) + ending + "next line";
        var (reply, _) = await ReadThroughToolAsync(source);

        Assert.Contains("lines 1-1.", reply, StringComparison.Ordinal);
        Assert.Contains("`startLine=2`", reply, StringComparison.Ordinal);
        Assert.DoesNotContain("partial", reply, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\n", 32_000)]
    [InlineData("\r", 32_000)]
    [InlineData("\r\n", 32_000)]
    [InlineData("\r\n", 31_999)]
    public async Task Final_line_break_past_the_budget_does_not_suggest_a_missing_line(string ending, int length)
    {
        var line = new string('x', length);
        var (reply, _) = await ReadThroughToolAsync(line + ending);

        Assert.Contains("lines 1-1. Only the final line break was omitted.", reply, StringComparison.Ordinal);
        Assert.DoesNotContain("startLine", reply, StringComparison.Ordinal);
        Assert.EndsWith(Environment.NewLine + Environment.NewLine + line, reply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Character_limit_in_a_later_line_restarts_that_line()
    {
        var source = "first\r\nsecond\n" + new string('x', 32_000);
        var (reply, _) = await ReadThroughToolAsync(source);

        Assert.Contains("lines 1-3 (last line partial)", reply, StringComparison.Ordinal);
        Assert.Contains("`startLine=3`", reply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ToolReturnsSmallFileContentVerbatim()
    {
        const string source = "## Workspace Load Failed\r\n\tline\n\u03b1\rend";

        var (reply, unsuccessful) = await ReadThroughToolAsync(source);

        Assert.Equal(source, reply);
        Assert.False(unsuccessful);
    }

    [Fact]
    public async Task ToolReportsCancellationAsUnsuccessful()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var (reply, unsuccessful) = await ReadThroughToolAsync("file content", cancellation.Token);

        Assert.Equal("`get_file_content` was cancelled.", reply);
        Assert.True(unsuccessful);
    }

    private static async Task<(string Reply, bool Unsuccessful)> ReadThroughToolAsync(
        string source,
        CancellationToken cancellationToken = default)
    {
        var path = Path.GetTempFileName();
        var call = new UsageToolCall
        {
            Id = 1,
            Name = "get_file_content",
            Started = TimeProvider.System.GetUtcNow(),
            Timestamp = TimeProvider.System.GetTimestamp(),
        };
        var previousCall = ToolTelemetry.SetUsageCall(call);
        try
        {
            await File.WriteAllTextAsync(path, source, Encoding.Unicode);
            var tools = new RoslynTools(NullLogger<RoslynTools>.Instance, SolutionManagerTestFactory.Create());
            var reply = await tools.GetFileContent(path, cancellationToken);
            return (reply, call.Unsuccessful);
        }
        finally
        {
            ToolTelemetry.SetUsageCall(previousCall);
            File.Delete(path);
        }
    }

    private sealed class CountingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            return read;
        }
    }

    private sealed class PendingReader : TextReader
    {
        public Task Entered => _entered.Task;

        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            _entered.SetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _release.TrySetResult();
            }

            base.Dispose(disposing);
        }

        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
