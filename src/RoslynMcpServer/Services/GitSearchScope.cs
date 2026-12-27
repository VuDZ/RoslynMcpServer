namespace RoslynMcpServer.Services;

/// <summary>Tracked and non-ignored untracked paths for one managed search, including their parent directories.</summary>
internal sealed class GitSearchScope
{
    internal HashSet<string> Files { get; } = new(InputPathCanon.Comparer);
    internal HashSet<string> Directories { get; } = new(InputPathCanon.Comparer);

    internal async Task<string?> PopulateAsync(
        CodeSearchSession session,
        IReadOnlyList<string> existingRoots,
        CancellationToken cancellationToken)
    {
        // A linked document can belong to a different worktree. Share each listing across inputs
        // and count the full pathspec, including its literal prefix, against the batch limit.
        var groups = new Dictionary<string, WorktreeInputs>(InputPathCanon.Comparer);
        var roots = existingRoots.Select(path => (Path: path, IsLink: false));
        var links = session.LinkedFiles.Select(path => (Path: path, IsLink: true));
        foreach (var (path, isLink) in roots.Concat(links))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (session.Expired)
            {
                return null;
            }

            var root = FindWorktree(path);
            if (root is null)
            {
                return $"No Git worktree found for `{path}`.";
            }

            if (!groups.TryGetValue(root, out var inputs))
            {
                inputs = new WorktreeInputs();
                groups.Add(root, inputs);
            }

            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            inputs.Add(relative, isLink);
        }

        foreach (var (root, inputs) in groups)
        {
            // A parent index may still track files ignored by a nested worktree. Only the nested
            // inputs own their paths. Unrequested siblings can still belong to the parent listing.
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            foreach (var (nested, nestedInputs) in groups)
            {
                if (nested.Length > prefix.Length && nested.StartsWith(prefix, InputPathCanon.Comparison))
                {
                    var relative = nested[prefix.Length..].Replace(Path.DirectorySeparatorChar, '/') + "/";
                    inputs.NestedWorktrees.Add((relative, nestedInputs));
                }
            }

            foreach (var batch in BatchPaths(inputs.Pathspecs))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = session.Remaining;
                if (remaining <= TimeSpan.Zero)
                {
                    return null;
                }

                var result = await GitChangedFilesHelper.ListSearchFilesAsync(root, batch, remaining, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!result.Success)
                {
                    return $"Git could not list paths in `{root}`. {result.Error}";
                }

                AddPaths(root, result.Output, inputs, session, cancellationToken);
            }
        }

        return null;
    }

    private static string? FindWorktree(string path)
    {
        // A linked worktree or submodule uses a .git file instead of a directory.
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            if (Path.Exists(Path.Combine(directory.FullName, ".git")))
            {
                return directory.FullName;
            }
        }

        return null;
    }

    private static string GetPathspec(string relative)
    {
        if (!OperatingSystem.IsWindows())
        {
            return ":(literal)" + relative;
        }

        // Even with core.ignorecase, Git needs icase for Windows pathspecs. Its case folding
        // misses non-ASCII names, and the index and disk can use different spellings. List the
        // nearest ASCII ancestor and check the original paths with the workspace comparer.
        var nonAscii = relative.AsSpan().IndexOfAnyInRange('\u0080', char.MaxValue);
        if (nonAscii >= 0)
        {
            var separator = relative.LastIndexOf('/', nonAscii);
            relative = separator < 0 ? "." : relative[..separator];
        }

        return ":(icase,literal)" + relative;
    }

    private static IEnumerable<List<string>> BatchPaths(HashSet<string> paths)
    {
        // Leave room for the executable, flags and argument quoting within the Windows command line limit.
        const int MaxCharacters = 24000;
        var batch = new List<string>();
        var length = 0;
        foreach (var path in paths)
        {
            if (batch.Count > 0 && length + path.Length + 3 > MaxCharacters)
            {
                yield return batch;
                batch = [];
                length = 0;
            }

            batch.Add(path);
            length += path.Length + 3;
        }

        yield return batch;
    }

    private void AddPaths(
        string root,
        string output,
        WorktreeInputs inputs,
        CodeSearchSession session,
        CancellationToken cancellationToken)
    {
        foreach (var range in output.AsSpan().Split('\0'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (session.Expired)
            {
                return;
            }

            var relative = output[range];
            if (relative.Length == 0 || relative.EndsWith('/') || !session.Includes(relative))
            {
                continue;
            }

            if (!inputs.Contains(relative))
            {
                continue;
            }

            var file = Path.GetFullPath(relative, root);
            Files.Add(file);
            for (var parent = Path.GetDirectoryName(file); parent is not null && Directories.Add(parent); parent = Path.GetDirectoryName(parent))
            {
                if (InputPathCanon.Comparer.Equals(parent, root))
                {
                    break;
                }
            }
        }
    }

    private sealed class WorktreeInputs
    {
        internal HashSet<string> Pathspecs { get; } = new(InputPathCanon.Comparer);
        internal List<(string Prefix, WorktreeInputs Inputs)> NestedWorktrees { get; } = [];

        internal void Add(string relative, bool isLink)
        {
            Pathspecs.Add(GetPathspec(relative));
            if (isLink)
            {
                _links.Add(relative);
            }
            else
            {
                _prefixes.Add(relative == "." ? string.Empty : relative.TrimEnd('/') + "/");
            }
        }

        internal bool Contains(string file)
        {
            foreach (var (prefix, inputs) in NestedWorktrees)
            {
                if (file.StartsWith(prefix, InputPathCanon.Comparison) && inputs.Requests(file[prefix.Length..]))
                {
                    return false;
                }
            }

            return Requests(file);
        }

        private bool Requests(string file)
        {
            if (_links.Contains(file))
            {
                return true;
            }

            foreach (var prefix in _prefixes)
            {
                if (file.StartsWith(prefix, InputPathCanon.Comparison))
                {
                    return true;
                }
            }

            return false;
        }

        private readonly HashSet<string> _links = new(InputPathCanon.Comparer);
        private readonly List<string> _prefixes = [];
    }
}
