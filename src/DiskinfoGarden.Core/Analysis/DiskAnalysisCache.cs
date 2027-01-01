using System.Diagnostics.CodeAnalysis;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Models;

namespace DiskinfoGarden.Core.Analysis;

/// <summary>
/// Session-scoped in-memory cache for DiskUsageAnalyzer results.
/// Decides whether to retain a scan result based on elapsed scan duration
/// rather than data size. Automatically discarded on process exit.
/// </summary>
public sealed class DiskAnalysisCache
{
    private readonly Dictionary<string, DiskAnalysisResult> _entries = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _entries.Count;

    public static bool ShouldCache(DiskAnalysisResult result, int thresholdSeconds)
    {
        if (result.WasCancelled || result.AbortedByNetworkFailure)
        {
            return false;
        }

        var threshold = TimeSpan.FromSeconds(Math.Max(0, thresholdSeconds));
        return result.Elapsed > threshold;
    }

    /// <summary>
    /// Evaluates a freshly completed scan result against the duration threshold.
    /// - If elapsed > threshold (and not cancelled/aborted): stores/updates cache and returns true.
    /// - If elapsed <= threshold (and not cancelled/aborted): removes any previous entry for this path and returns false.
    /// - If cancelled/aborted: never caches the partial result and preserves any previously cached valid entry.
    /// </summary>
    public bool UpdateAfterScan(string targetPath, DiskAnalysisResult result, int thresholdSeconds)
    {
        var key = NormalizeKey(targetPath);
        if (key is null)
        {
            return false;
        }

        if (result.WasCancelled || result.AbortedByNetworkFailure)
        {
            return false;
        }

        if (ShouldCache(result, thresholdSeconds))
        {
            _entries[key] = result;
            return true;
        }

        _entries.Remove(key);
        return false;
    }

    public bool TryGet(string targetPath, [NotNullWhen(true)] out DiskAnalysisResult? result)
    {
        result = null;
        var key = NormalizeKey(targetPath);
        if (key is null)
        {
            return false;
        }

        return _entries.TryGetValue(key, out result);
    }

    public bool Contains(string targetPath)
    {
        var key = NormalizeKey(targetPath);
        return key is not null && _entries.ContainsKey(key);
    }

    public void Clear() => _entries.Clear();

    private static string? NormalizeKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return LongPathHelper.NormalizeDirectoryPath(path);
        }
        catch
        {
            return null;
        }
    }
}
