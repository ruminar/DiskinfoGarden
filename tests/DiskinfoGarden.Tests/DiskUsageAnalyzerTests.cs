using DiskinfoGarden.Core.Analysis;
using Xunit;

namespace DiskinfoGarden.Tests;

public sealed class DiskUsageAnalyzerTests : IDisposable
{
    private readonly string _tempRoot;

    public DiskUsageAnalyzerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DiskinfoGarden_AnalysisTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup issues in temp folder.
        }
    }

    [Fact]
    public async Task AnalyzeAsync_AggregatesHierarchyAndSortsDescending()
    {
        var emptyDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "EmptyDir")).FullName;
        var smallDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "SmallDir")).FullName;
        var largeDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "LargeDir")).FullName;
        var nestedDir = Directory.CreateDirectory(Path.Combine(largeDir, "Nested")).FullName;

        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "zero.bin"), []);
        await File.WriteAllBytesAsync(Path.Combine(smallDir, "a.bin"), new byte[1000]);
        await File.WriteAllBytesAsync(Path.Combine(largeDir, "b.bin"), new byte[2000]);
        await File.WriteAllBytesAsync(Path.Combine(nestedDir, "c.bin"), new byte[5000]);

        var analyzer = new DiskUsageAnalyzer();
        var result = await analyzer.AnalyzeAsync(_tempRoot);

        Assert.False(result.WasCancelled);
        Assert.Equal(8000, result.ScannedBytes);
        Assert.Equal(4, result.ScannedFileCount);
        Assert.Equal(5, result.ScannedDirectoryCount);

        // Root subdirectories should be sorted descending by TotalSize: LargeDir (7000), SmallDir (1000), EmptyDir (0)
        Assert.Equal(3, result.RootNode.Subdirectories.Count);
        Assert.Equal("LargeDir", result.RootNode.Subdirectories[0].Name);
        Assert.Equal(7000, result.RootNode.Subdirectories[0].TotalSize);
        Assert.Equal(2, result.RootNode.Subdirectories[0].TotalFileCount);
        Assert.Equal("SmallDir", result.RootNode.Subdirectories[1].Name);
        Assert.Equal(1000, result.RootNode.Subdirectories[1].TotalSize);
        Assert.Equal("EmptyDir", result.RootNode.Subdirectories[2].Name);
        Assert.Equal(0, result.RootNode.Subdirectories[2].TotalSize);

        Assert.Equal(emptyDir, result.RootNode.Subdirectories[2].GetFullPath());
        Assert.InRange(result.RootNode.Subdirectories[0].ParentRatio, 0.87, 0.88);
    }

    [Fact]
    public async Task AnalyzeAsync_EvictsCachedFilesAboveThresholdAndReloadsOnDemand()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_tempRoot, "ManyFiles")).FullName;
        for (int i = 0; i < 5; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(sub, $"f{i}.bin"), new byte[100 + i]);
        }

        var analyzer = new DiskUsageAnalyzer();
        var result = await analyzer.AnalyzeAsync(_tempRoot, new DiskAnalysisOptions { MaxCachedFileEntries = 0 });

        var subNode = Assert.Single(result.RootNode.Subdirectories);
        Assert.True(subNode.FilesEvicted);
        Assert.Null(subNode.DirectFiles);
        Assert.Equal(5, subNode.TotalFileCount);

        var loaded = DiskUsageAnalyzer.LoadDirectFilesOnDemand(subNode);
        Assert.Equal(5, loaded.Count);
        Assert.Equal(104, loaded[0].Size); // Sorted descending
    }
}
