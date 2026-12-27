using System.Text;

namespace RoslynMcpServer.Tools;

internal sealed record FileContentPreview(
    string Content,
    int LastLine,
    bool IsTruncated = false,
    bool IsPartialLine = false,
    bool OnlyFinalLineBreakOmitted = false)
{
    internal const int CharacterLimit = 32_000;
    internal const int LineLimit = 500;
    internal const int TruncatedLineCount = 100;
    private const int ReadBufferSize = 1_024;

    internal static async Task<FileContentPreview> ReadAsync(
        TextReader reader,
        CancellationToken cancellationToken)
    {
        var buffer = new char[ReadBufferSize];
        var content = new StringBuilder(buffer.Length);
        var completedLines = 0;
        var linePreviewLength = 0;
        var previousCharacter = '\0';

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // One extra character distinguishes an exact fit from a truncated file.
            var charactersToRead = Math.Min(buffer.Length, CharacterLimit - content.Length + 1);
            var read = await reader.ReadAsync(buffer.AsMemory(0, charactersToRead), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                var lastLine = completedLines + (content.Length > 0 && previousCharacter is not ('\r' or '\n') ? 1 : 0);
                return new FileContentPreview(content.ToString(), lastLine);
            }

            for (var i = 0; i < read; i++)
            {
                var character = buffer[i];
                var continuesCrLf = previousCharacter == '\r' && character == '\n';
                if (completedLines == LineLimit && !continuesCrLf)
                {
                    return new FileContentPreview(content.ToString(0, linePreviewLength), TruncatedLineCount, IsTruncated: true);
                }

                if (content.Length == CharacterLimit)
                {
                    return await TruncateAtCharacterLimitAsync(
                        reader,
                        buffer,
                        content,
                        completedLines,
                        character,
                        cancellationToken).ConfigureAwait(false);
                }

                if (character is '\r' or '\n' && !continuesCrLf)
                {
                    completedLines++;
                    if (completedLines == TruncatedLineCount)
                    {
                        linePreviewLength = content.Length;
                    }
                }

                content.Append(character);
                previousCharacter = character;
            }
        }
    }

    internal static string ReadRange(
        TextReader reader,
        int startLine,
        int lineCount,
        long startColumn,
        CancellationToken cancellationToken)
    {
        const int ContentLimit = CharacterLimit - 160; // Reserve space for the continuation or EOF message.
        var endLine = checked(startLine + (lineCount - 1));
        var result = new StringBuilder();
        var line = 1;
        var prefixRemaining = ReadBufferSize;
        cancellationToken.ThrowIfCancellationRequested();
        while (reader.Peek() >= 0)
        {
            if (line >= startLine)
            {
                // A prefix plus a surrogate pair must fit before we start another line.
                if (line - startLine == LineLimit || result.Length + 15 > ContentLimit)
                {
                    return Truncated(1);
                }

                result.Append(line).Append(" | ");
            }

            var column = line == startLine ? startColumn : 1;
            var next = ReadLine(
                reader,
                line >= startLine ? result : null,
                column,
                ContentLimit,
                ref prefixRemaining,
                cancellationToken);
            if (next is { } nextColumn)
            {
                result.AppendLine();
                return Truncated(nextColumn);
            }

            if (line == endLine)
            {
                return Finish();
            }

            if (line >= startLine)
            {
                result.AppendLine();
            }

            line++;
        }

        if (line <= startLine)
        {
            throw new InvalidDataException($"Start line `{startLine}` is out of bounds (file has {line - 1} lines).");
        }

        return result.Append($"[!] Reached end of file. Returned {line - startLine} of requested {lineCount} lines.").ToString();

        string Truncated(long column)
        {
            result.Append($"[!] Range truncated. Continue with `startLine={line}`, `startColumn={column}`, `lineCount={endLine - line + 1}`.");
            return Finish();
        }

        string Finish()
        {
            // Binary images can start with several lines of ASCII. Check the full decoded prefix
            // even when the requested range ends before the first binary control character.
            while (prefixRemaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ReadTextCharacter(reader, ref prefixRemaining) < 0)
                {
                    break;
                }
            }

            return result.ToString();
        }
    }

    // ReadLine() allocates the entire line, even when skipping to a later page.
    private static long? ReadLine(
        TextReader reader,
        StringBuilder? result,
        long startColumn,
        int limit,
        ref int prefixRemaining,
        CancellationToken cancellationToken)
    {
        for (long column = 1; ; column++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = ReadTextCharacter(reader, ref prefixRemaining);
            if (value is -1 or '\r' or '\n')
            {
                if (startColumn > 1 && startColumn >= column)
                {
                    throw new InvalidDataException("`startColumn` is past the end of the line.");
                }

                if (value == '\r' && reader.Peek() == '\n')
                {
                    ReadTextCharacter(reader, ref prefixRemaining);
                }

                return null;
            }

            var character = (char)value;
            if (column < startColumn || result is null)
            {
                continue;
            }

            if (column == startColumn && char.IsLowSurrogate(character))
            {
                throw new InvalidDataException("Invalid `startColumn`. Use the first UTF-16 unit of a character.");
            }

            if (result.Length >= limit && !char.IsLowSurrogate(character))
            {
                return column;
            }

            result.Append(character);
        }
    }

    private static int ReadTextCharacter(TextReader reader, ref int prefixRemaining)
    {
        if (prefixRemaining > 0)
        {
            prefixRemaining--;
        }

        var value = reader.Read();
        if (value is >= 0 and < ' ' and not ('\t' or '\f' or '\r' or '\n'))
        {
            throw new InvalidDataException("Binary data detected. Use a text file.");
        }

        return value;
    }

    private static async Task<FileContentPreview> TruncateAtCharacterLimitAsync(
        TextReader reader,
        Memory<char> buffer,
        StringBuilder content,
        int completedLines,
        char nextCharacter,
        CancellationToken cancellationToken)
    {
        var continuesCrLf = content[^1] == '\r' && nextCharacter == '\n';
        if (char.IsHighSurrogate(content[^1]) && char.IsLowSurrogate(nextCharacter))
        {
            content.Length--;
        }

        var hasLineText = content[^1] is not ('\r' or '\n');
        var lastLine = completedLines + (hasLineText ? 1 : 0);
        if (continuesCrLf)
        {
            // The CR already counted this line. Omit both halves of the pair together.
            content.Length--;
        }

        var onlyFinalLineBreak = false;
        if (continuesCrLf || (hasLineText && nextCharacter is '\r' or '\n'))
        {
            // A final terminator does not create another line for read_file_range. The main read
            // stops at limit + 1, so only a possible LF and one following character remain to check.
            var lookahead = nextCharacter == '\r' ? 2 : 1;
            var count = await reader.ReadBlockAsync(buffer[..lookahead], cancellationToken).ConfigureAwait(false);
            onlyFinalLineBreak = count == 0 || (count == 1 && nextCharacter == '\r' && buffer.Span[0] == '\n');
        }

        return new FileContentPreview(
            content.ToString(),
            lastLine,
            IsTruncated: true,
            IsPartialLine: hasLineText && nextCharacter is not ('\r' or '\n'),
            OnlyFinalLineBreakOmitted: onlyFinalLineBreak);
    }
}
