namespace SolutionSearch;

internal sealed class SourceContent(string[] paths)
{
    internal int Count => paths.Length;
    internal long CachedBytes => _buffers?.Sum(buffer => buffer.LongLength) ?? 0;

    internal static SourceContent Cache(string[] paths, ParallelOptions parallel)
    {
        var buffers = new byte[paths.Length][];
        Parallel.For(0, paths.Length, parallel, id => buffers[id] = File.ReadAllBytes(paths[id]));
        return new SourceContent(paths) { _buffers = buffers };
    }

    // Keep decoding, BOM detection and line splitting identical. Each reader has its own cursor.
    internal StreamReader Open(int id) => _buffers is null
        ? File.OpenText(paths[id])
        : new StreamReader(new MemoryStream(_buffers[id], writable: false));

    private byte[][]? _buffers;
}
