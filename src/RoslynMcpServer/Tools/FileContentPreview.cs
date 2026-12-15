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
