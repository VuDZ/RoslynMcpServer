using System.Text.RegularExpressions;

namespace SolutionSearch;

internal sealed class SearchQuery
{
    internal string Label { get; }
    internal string Mode => _regex is null ? "text" : "regex";
    internal string Required { get; }

    internal SearchQuery(string label, string pattern, bool regex, bool ignoreCase)
    {
        Label = label;
        _pattern = pattern;
        _comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        Required = regex ? RequiredPrefix(pattern) : pattern;
        if (regex)
        {
            var flags = RegexOptions.CultureInvariant;
            if (ignoreCase)
            {
                flags |= RegexOptions.IgnoreCase;
            }

            _regex = new Regex(pattern, flags, TimeSpan.FromSeconds(2));
        }
    }

    internal bool IsMatch(string value) => _regex?.IsMatch(value) ?? value.Contains(_pattern, _comparison);

    internal static SearchQuery[] Create(Options options, string[] paths)
    {
        if (options.Queries.Count != 0)
        {
            return options.Queries.Select((q, i) =>
                new SearchQuery($"q{i + 1}", q.Pattern, q.Regex, options.IgnoreCase)).ToArray();
        }

        string sample = paths.Select(path => Path.GetFileNameWithoutExtension(path))
            .FirstOrDefault(name => name.Length >= 5 && name.All(char.IsAsciiLetter)) ?? "CancellationToken";
        return
        [
            new("sample-stem", sample, false, options.IgnoreCase),
            new("common", "public", false, options.IgnoreCase),
            new("unlikely", "NoSuchSearchSymbol_71b3ae9a", false, options.IgnoreCase),
            new("short", "if", false, options.IgnoreCase),
            new("prefix", @"\b" + sample + @"\w*", true, options.IgnoreCase),
            new("alternation", @"\b(class|struct)\s+\w+", true, options.IgnoreCase)
        ];
    }

    private static string RequiredPrefix(string pattern)
    {
        // Only a leading literal run in a restricted subset is proven mandatory. In particular,
        // alternation can bypass the run and inline options can change its comparison semantics.
        if (pattern.Contains('|') || pattern.Contains("(?", StringComparison.Ordinal))
        {
            return "";
        }

        var start = pattern.StartsWith('^') ? 1 : 0;
        if (pattern.AsSpan(start).StartsWith(@"\b", StringComparison.Ordinal))
        {
            start += 2;
        }

        var end = start;
        while (end < pattern.Length && (char.IsLetterOrDigit(pattern[end]) || pattern[end] == '_'))
        {
            end++;
        }

        if (end > start && end < pattern.Length && pattern[end] is '?' or '*' or '{')
        {
            end--;
        }

        return pattern[start..end];
    }

    private readonly string _pattern;
    private readonly StringComparison _comparison;
    private readonly Regex? _regex;
}
