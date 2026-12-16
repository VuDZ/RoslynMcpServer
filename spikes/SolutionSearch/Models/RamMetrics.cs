namespace SolutionSearch.Models;

internal sealed record RamMetrics(
    long CacheBytes,
    double CacheLoadMs,
    long CacheAllocatedBytes,
    long CacheManagedDeltaBytes,
    double IndexBuildMs,
    long IndexAllocatedBytes,
    long IndexManagedDeltaBytes,
    long PayloadBytes)
{
    public double ReadyMs => CacheLoadMs + IndexBuildMs;
    public long ManagedDeltaBytes => CacheManagedDeltaBytes + IndexManagedDeltaBytes;
}
