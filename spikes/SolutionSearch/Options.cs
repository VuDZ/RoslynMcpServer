namespace SolutionSearch;

internal sealed class Options
{
    internal string SolutionPath { get; private init; } = "";
    internal string Configuration { get; private set; } = "Release";
    internal string? Platform { get; private set; }
    internal int Workers { get; private set; } = Math.Min(4, Environment.ProcessorCount);
    internal int Runs { get; private set; } = 5;
    internal bool IgnoreCase { get; private set; }
    internal bool Ram { get; private set; }
    internal bool AllowPartial { get; private set; }
    internal string? ReportPath { get; private set; }
    internal List<(string Pattern, bool Regex)> Queries { get; } = [];

    internal static Options Parse(string[] args)
    {
        var options = new Options { SolutionPath = Path.GetFullPath(args[0]) };
        var extension = Path.GetExtension(options.SolutionPath).ToLowerInvariant();
        if (extension is not (".sln" or ".slnx") || !File.Exists(options.SolutionPath))
        {
            throw new ArgumentException("Supply an existing .sln or .slnx as the first argument.");
        }

        for (var i = 1; i < args.Length; i++)
        {
            var key = args[i];
            string Value()
            {
                if (++i >= args.Length || string.IsNullOrEmpty(args[i]))
                {
                    throw new ArgumentException($"Missing value for {key}.");
                }

                return args[i];
            }

            switch (key)
            {
                case "--text": options.Queries.Add((Value(), false)); break;
                case "--regex": options.Queries.Add((Value(), true)); break;
                case "--ignore-case": options.IgnoreCase = true; break;
                case "--ram": options.Ram = true; break;
                case "--allow-partial": options.AllowPartial = true; break;
                case "--configuration": options.Configuration = Value(); break;
                case "--platform": options.Platform = Value(); break;
                case "--runs": options.Runs = Positive(Value(), key, 1000); break;
                case "--workers": options.Workers = Positive(Value(), key, 128); break;
                case "--json": options.ReportPath = Path.GetFullPath(Value()); break;
                default: throw new ArgumentException($"Unknown option {key}.");
            }
        }

        if (options.ReportPath is { } output &&
            (Path.GetExtension(output).ToLowerInvariant() != ".json" || Path.Exists(output)
                || !Directory.Exists(Path.GetDirectoryName(output))))
        {
            throw new ArgumentException("Choose a new .json file in an existing directory. Reports are never overwritten.");
        }

        return options;
    }

    private static int Positive(string value, string name, int maximum)
    {
        if (int.TryParse(value, out var result) && result >= 1 && result <= maximum)
        {
            return result;
        }

        throw new ArgumentException($"{name} must be between 1 and {maximum}.");
    }
}
