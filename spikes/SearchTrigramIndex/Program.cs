using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SearchTrigramIndex;

internal static class Program
{
    private static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string root = Path.GetFullPath(args.Single());
        var files = GetManifest(root);
        var fingerprint = Fingerprint(root, files);
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.RuntimeIdentifier}");
        Console.WriteLine($"Files={files.Count} bytes={fingerprint.Bytes} sha256={fingerprint.Hash}");

        long baseline = GC.GetTotalMemory(forceFullCollection: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        var index = new TrigramIndex();
        for (var id = 0; id < files.Count; id++)
        {
            index.Refresh(id, files[id]);
        }

        double buildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        long retained = GC.GetTotalMemory(forceFullCollection: true) - baseline;
        Console.WriteLine($"Build={buildMs:F3} ms allocated={allocated} B retained~{retained} B");
        Console.WriteLine($"Keys={index.KeyCount} postings={index.PostingCount}");

        string[] literals = ["class DotNetCliRunner", "public", "NoSuchTrigram_6af9b25c", "public static static", "if", "└──"];
        foreach (var literal in literals)
        {
            Measure(files, index, literal, buildMs);
        }

        CheckUpdates(files, index);
        if (Fingerprint(root, GetManifest(root)) != fingerprint)
        {
            throw new InvalidOperationException("The corpus changed during the experiment. Discard these results.");
        }

        Console.WriteLine("All comparisons passed. Corpus fingerprint unchanged.");
    }

    private static List<string> GetManifest(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive
        };
        var files = Directory.EnumerateFiles(root, "*.cs", options)
            .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
                .Intersect(["bin", "obj"], StringComparer.OrdinalIgnoreCase).Any())
            .Order(StringComparer.Ordinal)
            .ToList();
        return files.Count > 0 ? files : throw new InvalidOperationException("No C# files found.");
    }

    private static (long Bytes, string Hash) Fingerprint(string root, List<string> files)
    {
        long bytes = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in files)
        {
            string relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            hash.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
            byte[] content = File.ReadAllBytes(path);
            bytes += content.Length;
            hash.AppendData(SHA256.HashData(content));
        }

        return (bytes, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static void Measure(List<string> files, TrigramIndex index, string literal, double buildMs)
    {
        const int Samples = 11;
        var scans = new double[Samples];
        var lookups = new double[Samples];
        var expected = Search(files, literal);
        var warm = Search(files, literal, index);
        CheckMatches(expected, warm, literal);

        for (var i = 0; i < Samples; i++)
        {
            bool scanFirst = i % 2 == 0;
            var first = Search(files, literal, scanFirst ? null : index);
            var second = Search(files, literal, scanFirst ? index : null);
            CheckMatches(first, second, literal);
            scans[i] = scanFirst ? first.Milliseconds : second.Milliseconds;
            lookups[i] = scanFirst ? second.Milliseconds : first.Milliseconds;
        }

        Array.Sort(scans);
        Array.Sort(lookups);
        double scan = scans[Samples / 2];
        double lookup = lookups[Samples / 2];
        string payoff = scan > lookup ? Math.Ceiling(buildMs / (scan - lookup)).ToString() : "none";
        Console.WriteLine(
            $"'{literal}' candidates={warm.Candidates} lines={warm.Matches.Count} " +
            $"scan={scan:F5} ms index={lookup:F5} ms break-even={payoff}");
    }

    private static Result Search(List<string> files, string literal, TrigramIndex? index = null)
    {
        long start = Stopwatch.GetTimestamp();
        var matches = new List<(int FileId, int Line)>();
        int candidates = 0;
        foreach (int id in index?.Candidates(literal) ?? Enumerable.Range(0, files.Count))
        {
            candidates++;
            int number = 0;
            foreach (var line in File.ReadLines(files[id]))
            {
                number++;
                if (line.Contains(literal, StringComparison.Ordinal))
                {
                    matches.Add((id, number));
                }
            }
        }

        return new Result(candidates, matches, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    private static void CheckMatches(Result expected, Result actual, string literal)
    {
        if (!expected.Matches.SequenceEqual(actual.Matches))
        {
            throw new InvalidOperationException($"Mismatch for '{literal}'.");
        }
    }

    private static void CheckUpdates(List<string> files, TrigramIndex index)
    {
        const string Original = "Before\U0001F300";
        const string Replacement = "Edited\U0001F300";
        const string Split = "ABCDE";
        string[] probes = [Original, Replacement, Split];
        int id = files.Count;
        var directory = Directory.CreateTempSubdirectory("SearchTrigramIndex-");
        string path = Path.Combine(directory.FullName, "Sample.cs");
        try
        {
            files.Add(path);
            File.WriteAllText(path, $"{Original}\nABC\nBCD\nCDE");
            ApplyAndCheck("add", () => index.Refresh(id, path), files, index, probes);
            if (!index.Candidates(Split).Contains(id) || Search(files, Split, index).Matches.Any(hit => hit.FileId == id))
            {
                throw new InvalidOperationException("Expected a candidate rejected by exact verification.");
            }

            // Simulate a missed change notification before refreshing the same file ID.
            File.WriteAllText(path, $"{Replacement}\nABC\nBCD\nCDE");
            var stale = Search(files, Replacement, index);
            var expected = Search(files, Replacement);
            if (expected.Matches.Count - stale.Matches.Count != 1)
            {
                throw new InvalidOperationException("Expected one missed hit with the stale index.");
            }

            Console.WriteLine("Before refresh, missed one new match as expected.");
            ApplyAndCheck("edit", () => index.Refresh(id, path), files, index, probes);
            File.Delete(path);
            files.RemoveAt(id);
            ApplyAndCheck("delete", () => index.Remove(id), files, index, probes);
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    private static void ApplyAndCheck(
        string operation,
        Action update,
        List<string> files,
        TrigramIndex index,
        string[] probes)
    {
        long start = Stopwatch.GetTimestamp();
        update();
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var counts = new List<int>();
        foreach (var literal in probes)
        {
            var result = Search(files, literal, index);
            CheckMatches(Search(files, literal), result, literal);
            counts.Add(result.Matches.Count);
        }

        Console.WriteLine($"{operation}={elapsed:F4} ms lines=[{string.Join(", ", counts)}]");
    }

    private sealed record Result(int Candidates, List<(int FileId, int Line)> Matches, double Milliseconds);
}
