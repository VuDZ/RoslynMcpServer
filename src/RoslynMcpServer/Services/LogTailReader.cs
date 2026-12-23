using System.Globalization;
using System.Text;

namespace RoslynMcpServer.Services;

/// <summary>Reads the newest matching lines, with older pages anchored to physical lines in the same file.</summary>
public static class LogTailReader
{
    // RF-065: a 40,000-line reply exceeded the client's 16 MiB JSON-RPC frame. See docs/tools.md#filesystem-utility--search.
    // Even six JSON escape bytes per UTF-16 code unit leave room for the envelope and cursor.
    internal const int PageChars = 65536;

    public static string ReadTail(
        string filePath,
        int lastNLines,
        string? filterKeyword,
        CancellationToken cancellationToken) =>
        ReadTail(filePath, lastNLines, filterKeyword, null, cancellationToken);

    internal static string ReadTail(
        string filePath,
        int lastNLines,
        string? filterKeyword,
        string? logCursor,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lastNLines);
        if (filterKeyword?.Length > PageChars)
        {
            throw new ArgumentException($"`filterKeyword` cannot exceed {PageChars} characters.");
        }

        var cursor = Cursor.Parse(logCursor, lastNLines);
        var keyword = string.IsNullOrWhiteSpace(filterKeyword) ? string.Empty : filterKeyword;
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return ReadPage(filePath, keyword, cursor, cancellationToken);
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(50 * attempt);
            }
        }
    }

    private static string ReadPage(string filePath, string keyword, Cursor cursor, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var tail = new Queue<Line>();
        var length = 0;
        var matches = 0;
        foreach (var line in ReadMatches(reader, keyword, cursor, cancellationToken))
        {
            if (matches < cursor.Remaining)
            {
                matches++;
            }

            length += line.Text.Length + Environment.NewLine.Length;
            tail.Enqueue(line);
            while (tail.Count > cursor.Remaining || length - Environment.NewLine.Length > PageChars
                || (tail.Count > 1 && line.Omitted > 0))
            {
                length -= tail.Dequeue().Text.Length + Environment.NewLine.Length;
            }
        }

        if (!tail.TryPeek(out var first))
        {
            return string.Empty;
        }

        var result = string.Join(Environment.NewLine, tail.Select(line => line.Text));
        var remaining = matches - tail.Count;
        if (remaining == 0 && first.Omitted == 0)
        {
            return result;
        }

        var next = first.Omitted > 0
            ? new Cursor(first.Number, first.Omitted, remaining + 1)
            : new Cursor(first.Number - 1, 0, remaining);
        var older = first.Omitted > 0 ? "the earlier part of the first line" : "older matches";
        return result + Environment.NewLine
            + $"[!] Log tail truncated. Repeat with the same file and filter and `logCursor={next}` for {older}.";
    }

    private static IEnumerable<Line> ReadMatches(
        StreamReader reader,
        string keyword,
        Cursor cursor,
        CancellationToken cancellationToken)
    {
        // ReadLine would allocate the entire line, which can itself be a multi-megabyte JSON message.
        // Overlap by one page so a keyword spanning a buffer boundary is still found.
        var buffer = new char[PageChars * 2];
        for (long number = 1; number <= cursor.LastLine; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = number == cursor.LastLine ? cursor.EndColumn : 0;
            // A continued line already matched, possibly in the suffix returned on the previous page.
            var matched = keyword.Length == 0 || end > 0;
            var used = 0;
            long discarded = 0;
            while (end == 0 || discarded + used < end)
            {
                var value = reader.Read();
                if (value is -1 or '\r' or '\n')
                {
                    var eof = value == -1 && used == 0;
                    if (end > 0 || (eof && cursor.LastLine != long.MaxValue))
                    {
                        throw new ArgumentException("The log is shorter than expected. Restart without `logCursor`.");
                    }

                    if (eof)
                    {
                        yield break;
                    }

                    if (value == '\r' && reader.Peek() == '\n')
                    {
                        reader.Read();
                    }

                    break;
                }

                if (used == buffer.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    matched = matched || buffer.AsSpan().Contains(keyword, StringComparison.OrdinalIgnoreCase);
                    Array.Copy(buffer, PageChars, buffer, 0, PageChars);
                    discarded += PageChars;
                    used = PageChars;
                }

                buffer[used++] = (char)value;
            }

            if (matched || buffer.AsSpan(0, used).Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                var start = Math.Max(0, used - PageChars);
                if (start > 0 && char.IsLowSurrogate(buffer[start]))
                {
                    start++;
                }

                yield return new Line(number, discarded + start, new string(buffer, start, used - start));
            }
        }
    }

    private readonly record struct Line(long Number, long Omitted, string Text);

    // Re-reading up to this position avoids holding files open or retaining log contents between calls.
    private readonly record struct Cursor(long LastLine, long EndColumn, int Remaining)
    {
        public override string ToString() => FormattableString.Invariant($"{LastLine}:{EndColumn}:{Remaining}");

        internal static Cursor Parse(string? value, int lastNLines)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return new Cursor(long.MaxValue, 0, lastNLines);
            }

            if (value.Length <= 50 && value.Split(':') is [var line, var end, var count]
                && long.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var last) && last is > 0 and < long.MaxValue
                && long.TryParse(end, NumberStyles.None, CultureInfo.InvariantCulture, out var column)
                && int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var remaining) && remaining > 0)
            {
                return new Cursor(last, column, remaining);
            }

            throw new ArgumentException("Invalid `logCursor`. Use the value returned by the previous log page.");
        }
    }
}
