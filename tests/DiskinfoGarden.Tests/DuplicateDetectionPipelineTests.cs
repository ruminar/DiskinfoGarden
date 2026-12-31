using DiskinfoGarden.Core.Duplicates;
using Xunit;

namespace DiskinfoGarden.Tests;

public sealed class DuplicateDetectionPipelineTests : IDisposable
{
    private readonly string _tempRoot;

    public DuplicateDetectionPipelineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DiskinfoGarden_DupTests_" + Guid.NewGuid().ToString("N"));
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
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public async Task DetectAsync_FiltersBySizePartialHeadTailAndFullSha256()
    {
        var dirA = Directory.CreateDirectory(Path.Combine(_tempRoot, "A")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_tempRoot, "B")).FullName;

        // 1. Exact duplicate (> 8KB)
        var payload = new byte[16_384];
        new Random(42).NextBytes(payload);
        await File.WriteAllBytesAsync(Path.Combine(dirA, "exact.bin"), payload);
        await File.WriteAllBytesAsync(Path.Combine(dirB, "exact_copy.bin"), payload);

        // 2. Same size, identical head 4KB, different tail 4KB (caught by Stage 2 tail hash)
        var diffTail = (byte[])payload.Clone();
        diffTail[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(Path.Combine(dirA, "diff_tail.bin"), diffTail);

        // 3. Same size, identical head 4KB and tail 4KB, different middle (caught by Stage 3 SHA-256)
        var diffMid = (byte[])payload.Clone();
        diffMid[8000] ^= 0xAA;
        await File.WriteAllBytesAsync(Path.Combine(dirB, "diff_mid.bin"), diffMid);

        // 4. Small files (< 8KB) exact match
        var small = new byte[2048];
        new Random(7).NextBytes(small);
        await File.WriteAllBytesAsync(Path.Combine(dirA, "small1.txt"), small);
        await File.WriteAllBytesAsync(Path.Combine(dirB, "small2.txt"), small);

        // 5. 0-byte files (always excluded even when MinFileSizeBytes = 0)
        await File.WriteAllBytesAsync(Path.Combine(dirA, "empty1.txt"), []);
        await File.WriteAllBytesAsync(Path.Combine(dirB, "empty2.txt"), []);

        var pipeline = new DuplicateDetectionPipeline();
        var result = await pipeline.DetectAsync(
            [_tempRoot, dirA], // Overlapping parent + child must not create self-duplicates!
            new DuplicateDetectionOptions { MinFileSizeBytes = 0 });

        Assert.False(result.WasCancelled);
        Assert.Equal(2, result.Groups.Count);

        // Sorted descending by reclaimable size: 16384 first, then 2048
        Assert.Equal(16_384, result.Groups[0].FileSize);
        Assert.Equal(2, result.Groups[0].Files.Count);
        Assert.Equal(16_384, result.Groups[0].ReclaimableBytes);

        Assert.Equal(2048, result.Groups[1].FileSize);
        Assert.Equal(2, result.Groups[1].Files.Count);
        Assert.Equal(2048, result.Groups[1].ReclaimableBytes);

        Assert.Equal(16_384 + 2048, result.TotalReclaimableBytes);
    }
}
