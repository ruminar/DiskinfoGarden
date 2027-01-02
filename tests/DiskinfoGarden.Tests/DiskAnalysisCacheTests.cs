using DiskinfoGarden.Core.Analysis;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Settings;
using Xunit;

namespace DiskinfoGarden.Tests;

public sealed class DiskAnalysisCacheTests
{
    private static DiskAnalysisResult CreateResult(
        string path,
        TimeSpan elapsed,
        bool cancelled = false,
        bool networkAbort = false)
    {
        var summary = new DriveSummary(path, "Test", 1000, 500, 500, 500, StorageType.LocalSsd, "NTFS", true, false);
        var root = new DirectoryNode(path, null);
        return new DiskAnalysisResult(
            DriveSummary: summary,
            RootNode: root,
            ScannedBytes: 500,
            ScannedFileCount: 10,
            ScannedDirectoryCount: 2,
            Issues: [],
            Elapsed: elapsed,
            WasCancelled: cancelled,
            AbortedByNetworkFailure: networkAbort,
            IsDriveRootScan: true,
            ScannedAtUtc: DateTime.UtcNow);
    }

    [Fact]
    public void UpdateAfterScan_CachesOnlyWhenElapsedExceedsThreshold()
    {
        var cache = new DiskAnalysisCache();

        var fastD = CreateResult(@"D:\", TimeSpan.FromMilliseconds(800));
        var exact20 = CreateResult(@"E:\", TimeSpan.FromSeconds(20));
        var slowC = CreateResult(@"C:\", TimeSpan.FromSeconds(20.1));

        Assert.False(cache.UpdateAfterScan(@"D:\", fastD, thresholdSeconds: 20));
        Assert.False(cache.UpdateAfterScan(@"E:\", exact20, thresholdSeconds: 20));
        Assert.True(cache.UpdateAfterScan(@"C:\", slowC, thresholdSeconds: 20));

        Assert.Equal(1, cache.Count);
        Assert.False(cache.TryGet(@"D:\", out _));
        Assert.False(cache.TryGet(@"E:\", out _));
        Assert.True(cache.TryGet(@"c:\", out var restored));
        Assert.Same(slowC, restored);
    }

    [Fact]
    public void UpdateAfterScan_NeverCachesCancelledAndPreservesExistingCache()
    {
        var cache = new DiskAnalysisCache();
        var validC = CreateResult(@"C:\", TimeSpan.FromSeconds(35));
        Assert.True(cache.UpdateAfterScan(@"C:\", validC, thresholdSeconds: 20));

        var cancelledC = CreateResult(@"C:\", TimeSpan.FromSeconds(40), cancelled: true);
        Assert.False(cache.UpdateAfterScan(@"C:\", cancelledC, thresholdSeconds: 20));

        Assert.True(cache.TryGet(@"C:\", out var restored));
        Assert.Same(validC, restored);
    }

    [Fact]
    public void UpdateAfterScan_ExplicitFasterRescanEvictsPreviousCache()
    {
        var cache = new DiskAnalysisCache();
        var slowC = CreateResult(@"C:\", TimeSpan.FromSeconds(30));
        Assert.True(cache.UpdateAfterScan(@"C:\", slowC, thresholdSeconds: 20));

        var fastRescanC = CreateResult(@"C:\", TimeSpan.FromSeconds(5));
        Assert.False(cache.UpdateAfterScan(@"C:\", fastRescanC, thresholdSeconds: 20));

        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet(@"C:\", out _));
    }

    [Fact]
    public void Clear_ReleasesAllCachedEntries()
    {
        var cache = new DiskAnalysisCache();
        cache.UpdateAfterScan(@"C:\", CreateResult(@"C:\", TimeSpan.FromSeconds(25)), 20);
        cache.UpdateAfterScan(@"Z:\Share", CreateResult(@"Z:\Share", TimeSpan.FromSeconds(45)), 20);
        Assert.Equal(2, cache.Count);

        cache.Clear();

        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet(@"C:\", out _));
        Assert.False(cache.TryGet(@"Z:\Share", out _));
    }

    [Fact]
    public void SettingsStore_PersistsCacheThresholdSeconds()
    {
        var tempDir = Path.Combine(AppContext.BaseDirectory, "_ctest_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new SettingsStore(tempDir);
            var settings = new AppSettings { DiskAnalysisCacheThresholdSeconds = 45 };
            store.Save(settings);

            var loaded = store.Load(out bool recovered);
            Assert.False(recovered);
            Assert.Equal(45, loaded.DiskAnalysisCacheThresholdSeconds);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SettingsStore_PersistsAndRemovesRecentPathCandidates()
    {
        var tempDir = Path.Combine(AppContext.BaseDirectory, "_rtest_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new SettingsStore(tempDir);
            var settings = new AppSettings();
            settings.AddRecentPath(@"\\sakura\D");
            settings.AddRecentPath(@"D:\ComfyUI");
            settings.AddRecentPath(@"\\SAKURA\d"); // case-insensitive dedup moves to top
            store.Save(settings);

            var loaded = store.Load(out bool recovered);
            Assert.False(recovered);
            Assert.Equal(2, loaded.RecentPaths.Count);
            Assert.Equal(@"\\SAKURA\d", loaded.RecentPaths[0]);
            Assert.Equal(@"D:\ComfyUI", loaded.RecentPaths[1]);

            Assert.True(loaded.RemoveRecentPath(@"\\sakura\D"));
            store.Save(loaded);

            var reloaded = store.Load(out _);
            var remaining = Assert.Single(reloaded.RecentPaths);
            Assert.Equal(@"D:\ComfyUI", remaining);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
