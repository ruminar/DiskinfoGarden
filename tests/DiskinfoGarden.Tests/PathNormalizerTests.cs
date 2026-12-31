using DiskinfoGarden.Core.Duplicates;
using Xunit;

namespace DiskinfoGarden.Tests;

public sealed class PathNormalizerTests
{
    [Fact]
    public void DeduplicateAndPruneTargets_RemovesChildPathsAndCaseDuplicates()
    {
        var input = new[]
        {
            @"D:\Photos\2026\",
            @"d:\photos",
            @"D:\Photos\",
            @"D:\Photos\2026\Summer",
            @"D:\Photos2\Archive"
        };

        var result = PathNormalizer.DeduplicateAndPruneTargets(input);

        Assert.Equal(2, result.EffectivePaths.Count);
        Assert.Contains(@"d:\photos", result.EffectivePaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(@"D:\Photos2\Archive", result.EffectivePaths, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, result.RemovedContainedPaths.Count);
    }

    [Fact]
    public void DeduplicateAndPruneTargets_HandlesUncPathsAndRootDrive()
    {
        var input = new[]
        {
            @"\\fileserver\share\media\raw",
            @"\\FILESERVER\Share\",
            @"\\fileserver\share2\docs"
        };

        var result = PathNormalizer.DeduplicateAndPruneTargets(input);

        Assert.Equal(2, result.EffectivePaths.Count);
        Assert.Contains(@"\\FILESERVER\Share\", result.EffectivePaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(@"\\fileserver\share2\docs", result.EffectivePaths, StringComparer.OrdinalIgnoreCase);
        Assert.Single(result.RemovedContainedPaths);
    }

    [Fact]
    public void IsSameOrSubPath_DoesNotConfusePrefixSiblingFolders()
    {
        Assert.True(PathNormalizer.IsSameOrSubPath(@"C:\Data", @"C:\Data\Sub"));
        Assert.True(PathNormalizer.IsSameOrSubPath(@"C:\", @"C:\Data"));
        Assert.False(PathNormalizer.IsSameOrSubPath(@"C:\Data", @"C:\DataBackup"));
    }
}
