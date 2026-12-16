using System.Buffers;

namespace RoslynMcpServer.Services;

/// <summary>
/// Splits decoded text like TextReader.ReadLine. A line borrows the buffer until the next call or disposal.
/// The caller owns the reader, including its encoding and BOM detection.
/// </summary>
internal sealed class SearchLineReader(TextReader source, Func<bool> shouldStop) : IDisposable
{
    internal const int BufferSize = 4096;

    public void Dispose() => ArrayPool<char>.Shared.Return(_buffer);

    internal bool TryReadLine(out ReadOnlySpan<char> line)
    {
        line = default;
        if (_completed || shouldStop())
        {
            return false;
        }

        // StreamReader.Read(Span<char>) may need several successful byte reads before a later one throws.
        // It then returns no character count, losing complete lines. Consume its buffered characters only
        // up to the next separator so a result limit can also stop before the failing read.
        var value = source.Read();
        if (_afterCarriageReturn && value == '\n')
        {
            value = source.Read();
        }

        var length = 0;
        while (value >= 0 && value is not ('\r' or '\n'))
        {
            if (length == _buffer.Length)
            {
                Grow();
            }

            _buffer[length++] = (char)value;
            if (length % BufferSize == 0 && shouldStop())
            {
                return false;
            }

            value = source.Read();
        }

        _afterCarriageReturn = value == '\r';
        _completed = value < 0;
        line = _buffer.AsSpan(0, length);
        return !_completed || length > 0;
    }

    private void Grow()
    {
        var larger = ArrayPool<char>.Shared.Rent(checked(_buffer.Length * 2));
        _buffer.CopyTo(larger, 0);
        ArrayPool<char>.Shared.Return(_buffer);
        _buffer = larger;
    }

    private char[] _buffer = ArrayPool<char>.Shared.Rent(BufferSize);
    private bool _afterCarriageReturn;
    private bool _completed;
}
