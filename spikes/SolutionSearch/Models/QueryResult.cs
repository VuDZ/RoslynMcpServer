namespace SolutionSearch.Models;

internal sealed record QueryResult(
    string Label,
    string Mode,
    string Plan,
    int Candidates,
    long MatchingLines,
    int MatchingFileNames,
    double FileNamesP50Ms,
    double ScanP50Ms,
    double ScanP95Ms,
    double? SelectP50Ms,
    double? IndexP50Ms,
    double? IndexP95Ms,
    double? Speedup,
    double? BreakEvenQueries,
    double? RamScanP50Ms,
    double? RamScanP95Ms,
    double? RamSelectP50Ms,
    double? RamIndexP50Ms,
    double? RamIndexP95Ms);
