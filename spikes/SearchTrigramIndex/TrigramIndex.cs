namespace SearchTrigramIndex;

internal sealed class TrigramIndex
{
    public int KeyCount => _postings.Count;
    public int PostingCount => _postings.Values.Sum(files => files.Count);

    public void Refresh(int fileId, string path)
    {
        var keys = new HashSet<ulong>();
        foreach (var line in File.ReadLines(path))
        {
            AddKeys(keys, line);
        }

        Remove(fileId);
        _fileKeys.Add(fileId, keys.ToArray());
        foreach (var key in keys)
        {
            if (!_postings.TryGetValue(key, out var files))
            {
                files = [];
                _postings.Add(key, files);
            }

            files.Add(fileId);
        }
    }

    public void Remove(int fileId)
    {
        // The previous contents are gone by the time a file change is reported.
        if (!_fileKeys.Remove(fileId, out var keys))
        {
            return;
        }

        foreach (var key in keys)
        {
            var files = _postings[key];
            files.Remove(fileId);
            if (files.Count == 0)
            {
                _postings.Remove(key);
            }
        }
    }

    public IEnumerable<int> Candidates(string literal)
    {
        var keys = new HashSet<ulong>();
        AddKeys(keys, literal);
        if (keys.Count == 0)
        {
            return _fileKeys.Keys.Order();
        }

        var lists = new List<HashSet<int>>(keys.Count);
        foreach (var key in keys)
        {
            if (!_postings.TryGetValue(key, out var files))
            {
                return [];
            }

            lists.Add(files);
        }

        // Intersection discards positions and line boundaries. The caller must verify every candidate.
        lists.Sort((left, right) => left.Count.CompareTo(right.Count));
        return lists[0].Where(id => lists.All(files => files.Contains(id))).Order();
    }

    private static void AddKeys(HashSet<ulong> keys, string text)
    {
        // Pack three UTF-16 code units to match ordinal comparisons, including unpaired surrogates.
        for (var i = 2; i < text.Length; i++)
        {
            keys.Add(((ulong)text[i - 2] << 32) | ((ulong)text[i - 1] << 16) | text[i]);
        }
    }

    private readonly Dictionary<ulong, HashSet<int>> _postings = [];
    private readonly Dictionary<int, ulong[]> _fileKeys = [];
}
