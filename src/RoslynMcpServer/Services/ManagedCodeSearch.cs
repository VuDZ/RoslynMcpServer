using Microsoft.Extensions.Logging;

namespace RoslynMcpServer.Services;

/// <summary>One managed scan. A read failure affects only the current file or directory enumeration.</summary>
internal sealed class ManagedCodeSearch
{
    internal TimeSpan Elapsed => _timeProvider.GetElapsedTime(_started);
    internal int FilesScanned { get; private set; }
    internal int FileReadErrors { get; private set; }
    internal int DirectoryEnumerationErrors { get; private set; }
    internal bool TimedOut { get; private set; }
    internal bool LimitReached => Matches.Count >= _maxResults;
    internal bool HasFailures => TimedOut || FileReadErrors > 0 || DirectoryEnumerationErrors > 0;
    internal IReadOnlyList<string> Matches => _matches;
    internal IReadOnlyList<string> FailureExamples => _failureExamples;

    internal ManagedCodeSearch(
        ILogger logger,
        int maxResults,
        int maxScanSeconds,
        Func<string, bool> isMatch,
        TimeProvider timeProvider)
    {
        _logger = logger;
        _maxResults = maxResults;
        _timeout = maxScanSeconds > 0 ? TimeSpan.FromSeconds(maxScanSeconds) : Timeout.InfiniteTimeSpan;
        _isMatch = isMatch;
        _timeProvider = timeProvider;
        _started = timeProvider.GetTimestamp();
    }

    internal void Scan(
        IReadOnlyList<string> roots,
        IReadOnlySet<string> excludedDirectories,
        (bool IncludeAll, HashSet<string> Extensions) filter,
        Func<string, IEnumerable<string>> enumerateFiles,
        Func<string, IEnumerable<string>> readLines,
        CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        foreach (var root in roots)
        {
            pending.Push(root);
            while (pending.TryPop(out var directory))
            {
                if (ShouldStop(cancellationToken))
                {
                    return;
                }

                QueueChildren(directory, pending, excludedDirectories, cancellationToken);
                if (TimedOut)
                {
                    return;
                }

                try
                {
                    foreach (var file in enumerateFiles(directory))
                    {
                        if (ShouldStop(cancellationToken))
                        {
                            return;
                        }

                        if (filter.IncludeAll || filter.Extensions.Contains(Path.GetExtension(file)))
                        {
                            ScanFile(file, readLines, cancellationToken);
                            if (ShouldStop(cancellationToken))
                            {
                                return;
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    DirectoryEnumerationErrors++;
                    RecordFailure(directory, ex);
                }
            }
        }

        // An empty directory, the last MoveNext or a failed read can itself cross the deadline.
        _ = ShouldStop(cancellationToken);
    }

    private void QueueChildren(
        string directory,
        Stack<string> pending,
        IReadOnlySet<string> excludedDirectories,
        CancellationToken cancellationToken)
    {
        try
        {
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (ShouldStop(cancellationToken))
                {
                    return;
                }

                if (!excludedDirectories.Contains(Path.GetFileName(child)))
                {
                    pending.Push(child);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DirectoryEnumerationErrors++;
            RecordFailure(directory, ex);
        }
    }

    private void ScanFile(
        string file,
        Func<string, IEnumerable<string>> readLines,
        CancellationToken cancellationToken)
    {
        FilesScanned++;
        if (FilesScanned % 1000 == 0)
        {
            _logger.LogInformation(
                "SearchCode progress: scanned={FilesScanned} matches={Matches} elapsedMs={ElapsedMs}",
                FilesScanned,
                Matches.Count,
                (long)Elapsed.TotalMilliseconds);
        }

        // File.ReadLines can fail on any MoveNext, even after returning matching lines from a VFS file.
        // Keep the iteration inside the boundary so earlier matches survive. See docs/field-feedback-2026-12/search.md.
        try
        {
            var lineNumber = 0;
            foreach (var line in readLines(file))
            {
                if (ShouldStop(cancellationToken))
                {
                    return;
                }

                lineNumber++;
                if (_isMatch(line))
                {
                    _matches.Add($"{file}:{lineNumber} | {line}");
                    if (LimitReached)
                    {
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileReadErrors++;
            RecordFailure(file, ex);
        }
    }

    private bool ShouldStop(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TimedOut = _timeout != Timeout.InfiniteTimeSpan && Elapsed >= _timeout;
        return TimedOut || LimitReached;
    }

    private void RecordFailure(string path, Exception ex)
    {
        const int maxExamples = 3;
        const int maxPathLength = 256;
        if (_failureExamples.Count < maxExamples)
        {
            var display = path.Length > maxPathLength ? "..." + path[^maxPathLength..] : path;
            _failureExamples.Add($"{display} ({ex.GetType().Name}, 0x{ex.HResult:X8})");
        }
    }

    private readonly ILogger _logger;
    private readonly int _maxResults;
    private readonly TimeSpan _timeout;
    private readonly Func<string, bool> _isMatch;
    private readonly TimeProvider _timeProvider;
    private readonly long _started;
    private readonly List<string> _matches = [];
    private readonly List<string> _failureExamples = [];
}
