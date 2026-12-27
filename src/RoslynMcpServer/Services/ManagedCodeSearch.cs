using System.IO.Enumeration;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RoslynMcpServer.Services.Models;

namespace RoslynMcpServer.Services;

/// <summary>One managed scan. A read failure affects only the current file or directory enumeration.</summary>
internal sealed class ManagedCodeSearch
{
    internal const int WorkerCount = 4;
    internal const int QueueCapacity = 32;
    internal const int MaxFailureGroups = 5;

    internal Guid ScanId => _session.Id;
    internal TimeSpan Elapsed { get; private set; }

    // Sum active worker time in enumeration/filtering and file reading/matching respectively.
    // These can overlap. Neither includes waiting for work, and their sum can exceed wall time.
    internal TimeSpan TraversalTime => TimeSpan.FromTicks(Interlocked.Read(ref _traversalTicks));
    internal TimeSpan ReadingTime => TimeSpan.FromTicks(Interlocked.Read(ref _readingTicks));
    internal int DirectoriesVisited => Volatile.Read(ref _directoriesVisited);
    internal int FilesEnumerated => Volatile.Read(ref _filesEnumerated);
    internal int FilesScanned => Volatile.Read(ref _filesScanned);
    internal int FileReadErrors => _fileReadErrors;
    internal int DirectoryEnumerationErrors => _directoryEnumerationErrors;
    internal bool TimedOut => _timedOut;
    internal bool CountOnly => _session.CountOnly;
    internal int? SkippedDirectories => _session.ExtraExclusions is null ? null : _session.SkippedDirectories;
    internal int ExcludedLinkedFiles => _session.ExcludedLinkedFiles;
    internal long MatchingLines => CountOnly ? Interlocked.Read(ref _countedLines) : Matches.Count;
    internal bool LimitReached => Matches.Count >= _maxResults;
    internal bool HasFailures => TimedOut || FileReadErrors > 0 || DirectoryEnumerationErrors > 0;
    internal IReadOnlyList<string> Matches => _matches;
    internal IReadOnlyList<string> FailureExamples => _failureExamples;
    internal IReadOnlyDictionary<(Type ExceptionType, int HResult), int>? FailureCounts => _failureCounts;

    internal ManagedCodeSearch(ILogger logger, CodeSearchSession session, FileNameListing listing)
        : this(logger, session, int.MaxValue, static _ => false)
    {
        _listing = listing;
    }

    internal ManagedCodeSearch(
        ILogger logger,
        CodeSearchSession session,
        int maxResults,
        Func<ReadOnlySpan<char>, bool> isMatch,
        Func<string, IEnumerable<SearchEntry>>? enumerate = null,
        Func<string, TextReader>? openFile = null)
    {
        _logger = logger;
        _maxResults = maxResults;
        _session = session;
        _isMatch = isMatch;
        _enumerate = enumerate ?? Enumerate;
        _openFile = openFile ?? (static path => new StreamReader(path));
    }

    internal async Task ScanAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _cancellationToken = cancellationToken;
        var workers = new Task[WorkerCount];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Run(RunWorkerAsync);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Elapsed = _session.Elapsed;
    }

    private static FileSystemEnumerable<SearchEntry> Enumerate(string directory) =>
        new(
            directory,
            static (ref FileSystemEntry entry) => new SearchEntry(entry.ToFullPath(), entry.IsDirectory),
            _enumerationOptions);

    private async Task RunWorkerAsync()
    {
        try
        {
            while (!ShouldStop())
            {
                var index = Interlocked.Increment(ref _nextRoot);
                if (index >= _session.Roots.Count)
                {
                    break;
                }

                WalkDirectory(_session.Roots[index]);
            }

            FinishItem();
            while (!ShouldStop() && await _queue.Reader.WaitToReadAsync(_cancellationToken).ConfigureAwait(false))
            {
                while (!ShouldStop() && _queue.Reader.TryRead(out var entry))
                {
                    if (entry.IsDirectory)
                    {
                        WalkDirectory(entry.Path);
                    }
                    else
                    {
                        ScanFile(entry.Path);
                    }

                    FinishItem();
                }
            }

            ScanLinkedFiles();
        }
        catch
        {
            _stopped = true;
            throw;
        }
        finally
        {
            // A fault, cancellation or limit must also wake idle workers. The caller joins every worker.
            _queue.Writer.TryComplete();
        }
    }

    private void ScanLinkedFiles()
    {
        // Preserve the priority of files under roots. A limit reached there avoids opening any links.
        var unavailable = _session.UnavailableLinkedFiles;
        while (!ShouldStop())
        {
            var index = Interlocked.Increment(ref _nextLink);
            if (index < unavailable.Count)
            {
                // A reappearing file may be ignored. Never open it without a positive scope decision.
                RecordReadFailure(unavailable[index], new IOException("Linked source unavailable during Git filtering."));
                continue;
            }

            index -= unavailable.Count;
            if (index >= _session.LinkedFiles.Count)
            {
                return;
            }

            var file = _session.LinkedFiles[index];
            if (_session.Includes(file))
            {
                ScanFile(file);
            }
        }
    }

    private bool TryQueue(SearchEntry entry)
    {
        // Count before publication so a fast consumer cannot finish the last item too early.
        Interlocked.Increment(ref _pending);
        if (_queue.Writer.TryWrite(entry))
        {
            return true;
        }

        Interlocked.Decrement(ref _pending);
        return false;
    }

    private void FinishItem()
    {
        if (Interlocked.Decrement(ref _pending) == 0)
        {
            // The final MoveNext or failing read may itself have crossed the deadline.
            _ = ShouldStop();
            _queue.Writer.TryComplete();
        }
    }

    private void WalkDirectory(string directory)
    {
        var parents = new Stack<(string Path, IEnumerator<SearchEntry> Entries)>();
        try
        {
            Push(directory);
            while (!ShouldStop() && parents.TryPeek(out var current))
            {
                var child = current.Entries.Current;
                if (TryQueue(child))
                {
                    Advance();
                    continue;
                }

                // Waiting to enqueue here could block every worker. On overflow walk depth-first.
                // Advance before descending so single-child paths do not retain a handle per level.
                if (child.IsDirectory)
                {
                    Advance();
                    Push(child.Path);
                }
                else
                {
                    ScanFile(child.Path);
                    Advance();
                }
            }
        }
        finally
        {
            while (parents.TryPop(out var parent))
            {
                parent.Entries.Dispose();
            }
        }

        void Push(string path)
        {
            parents.Push((path, EligibleChildren(path).GetEnumerator()));
            Advance();
        }

        void Advance()
        {
            var parent = parents.Peek();
            var started = _session.Clock.GetTimestamp();
            try
            {
                if (!ShouldStop() && parent.Entries.MoveNext())
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Interlocked.Increment(ref _directoryEnumerationErrors);
                RecordFailure(parent.Path, ex);
            }
            finally
            {
                Interlocked.Add(ref _traversalTicks, _session.Clock.GetElapsedTime(started).Ticks);
            }

            parents.Pop().Entries.Dispose();
        }
    }

    private IEnumerable<SearchEntry> EligibleChildren(string directory)
    {
        if (Interlocked.Increment(ref _directoriesVisited) % 1000 == 0)
        {
            LogProgress();
        }

        foreach (var entry in _enumerate(directory))
        {
            if (ShouldStop())
            {
                yield break;
            }

            if (entry.IsDirectory)
            {
                if (_session.ShouldVisitDirectory(directory, entry.Path))
                {
                    yield return entry;
                }

                continue;
            }

            if (Interlocked.Increment(ref _filesEnumerated) % 10000 == 0)
            {
                LogProgress();
            }

            if (_session.Includes(entry.Path))
            {
                yield return entry;
            }
        }
    }

    private void ScanFile(string file)
    {
        if (ShouldStop())
        {
            return;
        }

        if (_listing is not null)
        {
            if (_session.Roots.Count == 0 && !File.Exists(file))
            {
                RecordReadFailure(file, new IOException("Source file unavailable on disk."));
                return;
            }

            _listing.Consider(file);
            return;
        }

        if (Interlocked.Increment(ref _filesScanned) % 1000 == 0)
        {
            LogProgress();
        }

        var started = _session.Clock.GetTimestamp();
        long countedLines = 0;
        // A VFS file can fail after returning matching lines. Preserve those matches and continue
        // with other files. See docs/field-feedback-2026-12/search.md.
        try
        {
            using var source = _openFile(file);
            using var reader = new SearchLineReader(source, ShouldStop);
            var lineNumber = 0;
            while (reader.TryReadLine(out var line) && !ShouldStop())
            {
                lineNumber++;
                if (!_isMatch(line))
                {
                    continue;
                }

                if (CountOnly)
                {
                    countedLines++;
                    continue;
                }

                lock (_results)
                {
                    if (ShouldStop())
                    {
                        return;
                    }

                    _matches.Add($"{file}:{lineNumber} | {line}");
                    if (LimitReached)
                    {
                        _stopped = true;
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RecordReadFailure(file, ex);
        }
        finally
        {
            // Merge once per file, including lines seen before a timeout or mid-read failure.
            if (countedLines > 0)
            {
                Interlocked.Add(ref _countedLines, countedLines);
            }

            Interlocked.Add(ref _readingTicks, _session.Clock.GetElapsedTime(started).Ticks);
        }
    }

    private void LogProgress()
    {
        long matches;
        lock (_results)
        {
            matches = MatchingLines;
        }

        _logger.LogInformation(
            "SearchCode progress: scanId={ScanId} directories={Directories} enumerated={FilesEnumerated} scanned={FilesScanned} matches={Matches} traversalMs={TraversalMs} readMs={ReadMs} elapsedMs={ElapsedMs}",
            _session.Id,
            DirectoriesVisited,
            FilesEnumerated,
            FilesScanned,
            matches,
            (long)TraversalTime.TotalMilliseconds,
            (long)ReadingTime.TotalMilliseconds,
            (long)_session.Elapsed.TotalMilliseconds);
    }

    private bool ShouldStop()
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (!_stopped && _session.Expired)
        {
            // Publish one terminal result even if the last permitted match is committed concurrently.
            lock (_results)
            {
                if (!_stopped)
                {
                    _timedOut = true;
                    _stopped = true;
                }
            }
        }

        return _stopped;
    }

    private void RecordReadFailure(string path, Exception ex)
    {
        Interlocked.Increment(ref _fileReadErrors);
        RecordFailure(path, ex);
    }

    private void RecordFailure(string path, Exception ex)
    {
        const int MaxExamples = 3;
        const int MaxPathLength = 256;
        lock (_results)
        {
            // The first three paths may all show the same failure on a large scan.
            // Keep counting known causes even after the group cap. See docs/field-feedback-2026-12/verification-175/timing.md.
            _failureCounts ??= [];
            var key = (ex.GetType(), ex.HResult);
            if (_failureCounts.TryGetValue(key, out var count) || _failureCounts.Count < MaxFailureGroups)
            {
                _failureCounts[key] = count + 1;
            }

            if (_failureExamples.Count < MaxExamples)
            {
                var display = path.Length > MaxPathLength ? "..." + path[^MaxPathLength..] : path;
                _failureExamples.Add($"{display} ({ex.GetType().Name}, 0x{ex.HResult:X8})");
            }
        }
    }

    // Preserve Directory.EnumerateFiles' handling of hidden, system and inaccessible entries.
    private static readonly EnumerationOptions _enumerationOptions = new() { AttributesToSkip = 0, IgnoreInaccessible = false };
    private readonly FileNameListing? _listing;
    private readonly ILogger _logger;
    private readonly int _maxResults;
    private readonly CodeSearchSession _session;
    private readonly Func<ReadOnlySpan<char>, bool> _isMatch;
    private readonly Func<string, IEnumerable<SearchEntry>> _enumerate;
    private readonly Func<string, TextReader> _openFile;
    private readonly Channel<SearchEntry> _queue = Channel.CreateBounded<SearchEntry>(QueueCapacity);
    private readonly Lock _results = new();
    private readonly List<string> _matches = [];
    private readonly List<string> _failureExamples = [];
    private Dictionary<(Type ExceptionType, int HResult), int>? _failureCounts;
    private CancellationToken _cancellationToken;
    private int _nextRoot = -1;
    private int _nextLink = -1;
    private int _pending = WorkerCount; // Each worker supplies roots before draining queued descendants.
    private volatile bool _stopped;
    private volatile bool _timedOut;
    private int _directoriesVisited;
    private int _filesEnumerated;
    private int _filesScanned;
    private int _fileReadErrors;
    private int _directoryEnumerationErrors;
    private long _traversalTicks;
    private long _readingTicks;
    private long _countedLines;
}
