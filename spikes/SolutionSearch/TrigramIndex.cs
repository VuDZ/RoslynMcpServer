namespace SolutionSearch;

/// <summary>Immutable index for a single solution snapshot. Every candidate still needs exact verification.</summary>
internal sealed class TrigramIndex
{
    internal int Postings => _ids.Length;
    internal int OccupiedBuckets => CountBuckets();
    internal long PayloadBytes => ((long)_offsets.Length + _ids.Length + _unicodeFiles.Length) * sizeof(int);
    internal int UnicodeFallbackFiles => _unicodeFiles.Length;

    internal TrigramIndex(SourceContent content, bool ignoreCase, ParallelOptions parallel)
    {
        _ignoreCase = ignoreCase;
        var keys = new int[content.Count][];
        var fallback = new bool[content.Count];
        Parallel.For(
            0,
            content.Count,
            parallel,
            static () => new HashSet<int>(),
            (id, _, unique) =>
            {
                unique.Clear();
                using var reader = content.Open(id);
                while (reader.ReadLine() is { } line)
                {
                    if (ignoreCase && (fallback[id] || !System.Text.Ascii.IsValid(line)))
                    {
                        // An ASCII-only fold cannot safely exclude a Unicode file for an ignore-case search.
                        fallback[id] = true;
                        unique.Clear();
                        continue;
                    }

                    AddKeys(line, unique);
                }

                keys[id] = unique.ToArray();
                return unique;
            },
            static _ => { });

        _unicodeFiles = Enumerable.Range(0, content.Count).Where(id => fallback[id]).ToArray();
        _ids = Pack(keys);
    }

    internal int[]? Candidates(string required)
    {
        if (required.Length < 3 || (_ignoreCase && !System.Text.Ascii.IsValid(required)))
        {
            return null;
        }

        // See VladD2/tgrep, tgrep-core/src/query.rs. Start with the shortest posting list.
        // Checking fewer required trigrams only widens the candidate set.
        var keys = new HashSet<int>();
        AddKeys(required, keys);
        var rare = keys.OrderBy(key => _offsets[key + 1] - _offsets[key]).Take(8).ToArray();
        var result = new List<int>(_unicodeFiles);
        foreach (var id in Posting(rare[0]))
        {
            if (ContainsAll(id, rare))
            {
                result.Add(id);
            }
        }

        return result.ToArray();
    }

    private int CountBuckets()
    {
        var count = 0;
        for (var key = 0; key < BucketCount; key++)
        {
            if (_offsets[key] < _offsets[key + 1])
            {
                count++;
            }
        }

        return count;
    }

    private int[] Pack(int[][] keys)
    {
        foreach (var file in keys)
        {
            foreach (var key in file)
            {
                _offsets[key]++;
            }
        }

        for (var i = 1; i < _offsets.Length; i++)
        {
            _offsets[i] = checked(_offsets[i] + _offsets[i - 1]);
        }

        // Write backwards so each posting is sorted. End offsets become start offsets in place.
        var ids = new int[_offsets[^1]];
        for (var id = keys.Length - 1; id >= 0; id--)
        {
            foreach (var key in keys[id])
            {
                ids[--_offsets[key]] = id;
            }
        }

        return ids;
    }

    private bool ContainsAll(int id, int[] rare)
    {
        for (var i = 1; i < rare.Length; i++)
        {
            if (Posting(rare[i]).BinarySearch(id) < 0)
            {
                return false;
            }
        }

        return true;
    }

    private ReadOnlySpan<int> Posting(int key) => _ids.AsSpan(_offsets[key], _offsets[key + 1] - _offsets[key]);

    private void AddKeys(string text, HashSet<int> keys)
    {
        // Hash collisions admit additional candidates. They never decide the final match.
        ulong window = 0;
        for (var i = 0; i < text.Length; i++)
        {
            char value = text[i];
            if (_ignoreCase && char.IsAsciiLetterLower(value))
            {
                value = char.ToUpperInvariant(value);
            }

            window = ((window << 16) | value) & 0xFFFF_FFFF_FFFFUL;
            if (i >= 2)
            {
                keys.Add((int)(unchecked(window * 11400714819323198485UL) >> (64 - BucketBits)));
            }
        }
    }

    private const int BucketBits = 18;
    private const int BucketCount = 1 << BucketBits;
    private readonly bool _ignoreCase;
    private readonly int[] _offsets = new int[BucketCount + 1];
    private readonly int[] _ids;
    private readonly int[] _unicodeFiles;
}
