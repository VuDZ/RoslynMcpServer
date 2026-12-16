using Microsoft.Extensions.Logging;

namespace RoslynMcpServer.Services;

/// <summary>One managed scan. A read failure affects only the current file or directory enumeration.</summary>
internal sealed class ManagedCodeSearch
{
    internal TimeSpan TraversalTime => _session.Clock.GetElapsedTime(_walkStarted) - ReadingTime;
    internal TimeSpan ReadingTime { get; private set; }
    internal int DirectoriesVisited { get; private set; }
    internal int FilesEnumerated { get; private set; }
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
        CodeSearchSession session,
        int maxResults,
        Func<string, bool> isMatch)
    {
        _logger = logger;
        _maxResults = maxResults;
        _session = session;
        _isMatch = isMatch;
    }

    internal void Scan(
        Func<string, IEnumerable<string>> enumerateFiles,
        Func<string, IEnumerable<string>> readLines,
        CancellationToken cancellationToken)
    {
        _walkStarted = _session.Clock.GetTimestamp();
        var pending = new Stack<string>();
        foreach (var root in _session.Roots)
        {
            pending.Push(root);
            while (pending.TryPop(out var directory))
            {
                if (ShouldStop(cancellationToken))
                {
                    return;
                }

                DirectoriesVisited++;
                if (DirectoriesVisited % 1000 == 0)
                {
                    LogProgress();
                }

                QueueChildren(directory, pending, cancellationToken);
                if (TimedOut)
                {
                    return;
                }

                ScanDirectory(directory, enumerateFiles, readLines, cancellationToken);
                if (TimedOut || LimitReached)
                {
                    return;
                }
            }
        }

        foreach (var file in _session.LinkedFiles)
        {
            if (ShouldStop(cancellationToken))
            {
                return;
            }

            ScanFile(file, readLines, cancellationToken);
        }

        // An empty directory, the last MoveNext or a failed read can itself cross the deadline.
        _ = ShouldStop(cancellationToken);
    }

    private void QueueChildren(
        string directory,
        Stack<string> pending,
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

                if (!_session.ExcludedDirectories.Contains(Path.GetFileName(child)))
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

    private void ScanDirectory(
        string directory,
        Func<string, IEnumerable<string>> enumerateFiles,
        Func<string, IEnumerable<string>> readLines,
        CancellationToken cancellationToken)
    {
        try
        {
            foreach (var file in enumerateFiles(directory))
            {
                if (ShouldStop(cancellationToken))
                {
                    return;
                }

                FilesEnumerated++;
                if (FilesEnumerated % 10000 == 0)
                {
                    LogProgress();
                }

                if (_session.Includes(file))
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

    private void ScanFile(
        string file,
        Func<string, IEnumerable<string>> readLines,
        CancellationToken cancellationToken)
    {
        FilesScanned++;
        if (FilesScanned % 1000 == 0)
        {
            LogProgress();
        }

        var started = _session.Clock.GetTimestamp();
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
        finally
        {
            ReadingTime += _session.Clock.GetElapsedTime(started);
        }
    }

    private void LogProgress()
    {
        _logger.LogInformation(
            "SearchCode progress: scanId={ScanId} directories={Directories} enumerated={FilesEnumerated} scanned={FilesScanned} matches={Matches} traversalMs={TraversalMs} readMs={ReadMs} elapsedMs={ElapsedMs}",
            _session.Id,
            DirectoriesVisited,
            FilesEnumerated,
            FilesScanned,
            Matches.Count,
            (long)TraversalTime.TotalMilliseconds,
            (long)ReadingTime.TotalMilliseconds,
            (long)_session.Elapsed.TotalMilliseconds);
    }

    private bool ShouldStop(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TimedOut = _session.Expired;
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

    private long _walkStarted;
    private readonly ILogger _logger;
    private readonly int _maxResults;
    private readonly CodeSearchSession _session;
    private readonly Func<string, bool> _isMatch;
    private readonly List<string> _matches = [];
    private readonly List<string> _failureExamples = [];
}
