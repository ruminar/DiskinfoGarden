using System.Buffers.Binary;
using System.IO.Compression;
using DiskinfoGarden.Core.Duplicates;
using DiskinfoGarden.Core.Export;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Operations;
using DiskinfoGarden.Core.Settings;
using Xunit;

namespace DiskinfoGarden.Tests;

public sealed class UnDupTests : IDisposable
{
    private readonly string _tempRoot;

    public UnDupTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DiskinfoGarden_UnDupTests_" + Guid.NewGuid().ToString("N"));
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

    private static DuplicateDetectionPipeline CreatePipeline() =>
        new(new StorageProfileDetector(), new FileSystemScanner(), new HashService(), new HardLinkChecker());

    /// <summary>
    /// Creates a deterministic byte buffer of <paramref name="fileSize"/> filled with <paramref name="baseFill"/>,
    /// then paints each sampled segment (using ComputeSegmentOffsets) with the byte from <paramref name="segmentFillBytes"/>.
    /// </summary>
    private static byte[] MakeSegmentedBytes(int fileSize, int segmentSize, byte[] segmentFillBytes, byte baseFill = 0x55)
    {
        var data = new byte[fileSize];
        Array.Fill(data, baseFill);
        var offsets = DuplicateDetectionOptions.ComputeSegmentOffsets(fileSize, segmentSize, segmentFillBytes.Length);
        for (int i = 0; i < segmentFillBytes.Length; i++)
        {
            Array.Fill(data, segmentFillBytes[i], (int)offsets[i], segmentSize);
        }
        return data;
    }

    // --- 1. Mode Resolution & Segment Offset Layout ---

    [Fact]
    public void ResolveComparisonMode_RespectsThresholdSegmentTotalAndUnlimited()
    {
        long threshold = 100L * 1024 * 1024; // 100 MiB
        long segSize = 512L * 1024;          // 0.5 MiB
        int segCount = 10;                   // total = 5 MiB

        Assert.Equal(DuplicateComparisonMode.FullCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(50L * 1024 * 1024, false, threshold, segSize, segCount));
        Assert.Equal(DuplicateComparisonMode.FullCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(threshold, false, threshold, segSize, segCount));
        Assert.Equal(DuplicateComparisonMode.QuickCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(threshold + 1, false, threshold, segSize, segCount));

        // T = 0: L <= N*C -> FullCheck; L > N*C -> QuickCheck
        Assert.Equal(DuplicateComparisonMode.FullCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(segCount * segSize, false, 0, segSize, segCount));
        Assert.Equal(DuplicateComparisonMode.QuickCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(segCount * segSize + 1, false, 0, segSize, segCount));

        // Unlimited -> always FullCheck
        Assert.Equal(DuplicateComparisonMode.FullCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(50L * 1024 * 1024 * 1024, true, threshold, segSize, segCount));

        // 64-bit overflow guard
        Assert.Equal(DuplicateComparisonMode.FullCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(long.MaxValue, false, 0, long.MaxValue / 4, 10));
    }

    [Fact]
    public void ComputeSegmentOffsets_AlwaysIncludesHeadAndTailEvenlySpacedNonOverlapping()
    {
        long fileSize = 500L * 1024 * 1024; // 500 MiB
        long segSize = 512L * 1024;         // 0.5 MiB
        var offsets = DuplicateDetectionOptions.ComputeSegmentOffsets(fileSize, segSize, 10);

        Assert.Equal(10, offsets.Length);
        Assert.Equal(0, offsets[0]);
        Assert.Equal(fileSize - segSize, offsets[^1]);

        for (int i = 1; i < offsets.Length; i++)
        {
            Assert.True(offsets[i] >= offsets[i - 1] + segSize, "Segments must be strictly ascending and non-overlapping.");
        }
    }

    // --- 2. FullCheck Behavior ---

    [Fact]
    public async Task DetectAsync_FullCheck_DetectsMiddleMismatchAndIgnoresZeroBytesAndDoesNotFlagCorrupt()
    {
        var dir = Path.Combine(_tempRoot, "fullcheck");
        Directory.CreateDirectory(dir);

        // 0-byte files always excluded
        await File.WriteAllBytesAsync(Path.Combine(dir, "empty1.bin"), []);
        await File.WriteAllBytesAsync(Path.Combine(dir, "empty2.bin"), []);

        var zeroTailData = MakeSegmentedBytes(32 * 1024, 1024, [0xAA, 0xBB, 0xCC, 0x00]);
        await File.WriteAllBytesAsync(Path.Combine(dir, "same1.bin"), zeroTailData);
        await File.WriteAllBytesAsync(Path.Combine(dir, "same2.bin"), zeroTailData);

        var midDiffData = (byte[])zeroTailData.Clone();
        midDiffData[16 * 1024] = 0xEE;
        await File.WriteAllBytesAsync(Path.Combine(dir, "mid_diff.bin"), midDiffData);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckUnlimited = false,
            FullCheckThresholdBytes = 1024 * 1024,
            QuickCheckSegmentSizeBytes = 1024,
            QuickCheckSegmentCount = 4,
            DetectSuspectedCorruption = true
        };

        var result = await pipeline.DetectAsync([dir], options);

        var group = Assert.Single(result.Groups);
        Assert.Equal(DuplicateComparisonMode.FullCheck, group.ComparisonMode);
        Assert.Equal(2, group.Files.Count);
        Assert.All(group.Files, f =>
        {
            Assert.Equal(DuplicateMatchKind.ExactMatch, f.MatchKind);
            Assert.False(f.IsSuspectedCorrupt);
        });
        Assert.DoesNotContain(group.Files, f => f.FileName == "mid_diff.bin");
    }

    // --- 3. Real-World Checkpoint v1 vs v2 Rejection (Head & Tail Same, Middle Different) ---

    [Fact]
    public async Task DetectAsync_QuickCheck_RejectsDifferentCheckpointsWithIdenticalHeadAndTail()
    {
        var dir = Path.Combine(_tempRoot, "checkpoints_v1_v2");
        Directory.CreateDirectory(dir);

        const int fileSize = 200 * 1024;
        const int segSize = 4 * 1024;
        // 10 segments: head (0) and tail (9) identical, interior segments (1..8) differ (non-zero)
        var v1 = MakeSegmentedBytes(fileSize, segSize, [0x11, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8, 0x99]);
        var v2 = MakeSegmentedBytes(fileSize, segSize, [0x11, 0xB1, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0x99]);

        await File.WriteAllBytesAsync(Path.Combine(dir, "anikawaxl_v1.safetensors"), v1);
        await File.WriteAllBytesAsync(Path.Combine(dir, "anikawaxl_v2.safetensors"), v2);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSegmentSizeBytes = segSize,
            QuickCheckSegmentCount = 10,
            DetectSuspectedCorruption = true
        };

        var result = await pipeline.DetectAsync([dir], options);

        // Non-zero mismatch at interior segment -> immediately pruned, ZERO false matches!
        Assert.Empty(result.Groups);
    }

    // --- 4. Zero-Tolerant Distributed Sampling: 10/10 Probable + 9/10 Interior Zero Corrupt ---

    [Fact]
    public async Task DetectAsync_QuickCheck_DetectsProbableAndInteriorZeroCorruptAndComputesReclaimable()
    {
        var dir = Path.Combine(_tempRoot, "distributed_quick");
        Directory.CreateDirectory(dir);

        const int fileSize = 200 * 1024;
        const int segSize = 4 * 1024;

        byte[] healthySegs = [0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xA0];
        byte[] corruptSegs = [0x10, 0x20, 0x30, 0x40, 0x00, 0x60, 0x70, 0x80, 0x90, 0xA0]; // seg 4 is all-zero!
        byte[] nonZeroDiff = [0x10, 0x20, 0x30, 0x40, 0x50, 0x66, 0x70, 0x80, 0x90, 0xA0]; // seg 5 non-zero diff against ALL -> pruned!

        await File.WriteAllBytesAsync(Path.Combine(dir, "A1.dat"), MakeSegmentedBytes(fileSize, segSize, healthySegs, baseFill: 0xAA));
        await File.WriteAllBytesAsync(Path.Combine(dir, "A2.dat"), MakeSegmentedBytes(fileSize, segSize, healthySegs, baseFill: 0xBB));
        await File.WriteAllBytesAsync(Path.Combine(dir, "A_corrupt.dat"), MakeSegmentedBytes(fileSize, segSize, corruptSegs));
        await File.WriteAllBytesAsync(Path.Combine(dir, "B_diff.dat"), MakeSegmentedBytes(fileSize, segSize, nonZeroDiff));

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSegmentSizeBytes = segSize,
            QuickCheckSegmentCount = 10,
            DetectSuspectedCorruption = true
        };

        var result = await pipeline.DetectAsync([dir], options);

        var group = Assert.Single(result.Groups);
        Assert.Equal(DuplicateComparisonMode.QuickCheck, group.ComparisonMode);
        Assert.Equal(3, group.Files.Count);
        Assert.DoesNotContain(group.Files, f => f.FileName == "B_diff.dat");
        Assert.True(group.HasProbableMatches);
        Assert.True(group.HasSuspectedCorruption);

        var a1 = group.Files.Single(f => f.FileName == "A1.dat");
        var a2 = group.Files.Single(f => f.FileName == "A2.dat");
        var ac = group.Files.Single(f => f.FileName == "A_corrupt.dat");

        Assert.Equal(DuplicateMatchKind.ProbableMatch, a1.MatchKind);
        Assert.Equal(a1.SubGroupLabel, a2.SubGroupLabel);
        Assert.Equal(10, a1.MatchedSegmentCount);
        Assert.Equal(10, a1.TotalSegmentCount);
        Assert.False(a1.IsSuspectedCorrupt);

        Assert.True(ac.IsSuspectedCorrupt);
        Assert.Equal(9, ac.MatchedSegmentCount);
        Assert.Equal(10, ac.TotalSegmentCount);

        // Reclaimable: 1 excess from {A1, A2} + 1 corrupt with healthy keeper = 2 * fileSize
        Assert.Equal(2L * fileSize, group.ReclaimableBytes);
    }

    // --- 5. Requirement #1: No Partner Swapping Across Segments ---

    [Fact]
    public async Task DetectAsync_QuickCheck_NeverSwapsComparisonPartnersAcrossSegments()
    {
        var dir = Path.Combine(_tempRoot, "no_partner_swap");
        Directory.CreateDirectory(dir);

        const int fileSize = 200 * 1024;
        const int segSize = 4 * 1024;

        // A matches C at seg 1 (differs from B), then A matches B at seg 2 (differs from C).
        // No single pair agrees across all segments -> MUST return 0 groups!
        var fileA = MakeSegmentedBytes(fileSize, segSize, [0x10, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE]);
        var fileB = MakeSegmentedBytes(fileSize, segSize, [0x10, 0x99, 0xBB, 0xCC, 0xDD, 0xEE]);
        var fileC = MakeSegmentedBytes(fileSize, segSize, [0x10, 0xAA, 0x88, 0xCC, 0xDD, 0xEE]);

        await File.WriteAllBytesAsync(Path.Combine(dir, "A.bin"), fileA);
        await File.WriteAllBytesAsync(Path.Combine(dir, "B.bin"), fileB);
        await File.WriteAllBytesAsync(Path.Combine(dir, "C.bin"), fileC);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSegmentSizeBytes = segSize,
            QuickCheckSegmentCount = 6,
            DetectSuspectedCorruption = true
        };

        var result = await pipeline.DetectAsync([dir], options);
        Assert.Empty(result.Groups);
    }

    // --- 6. Requirement #1: No Corrupt-Bridge Merging into Same ProbableMatch Subgroup ---

    [Fact]
    public async Task DetectAsync_QuickCheck_CorruptBridgeNeverMergesIncompatibleProbableSubgroups()
    {
        var dir = Path.Combine(_tempRoot, "corrupt_bridge");
        Directory.CreateDirectory(dir);

        const int fileSize = 200 * 1024;
        const int segSize = 4 * 1024;

        // A1, A2 have seg 2 = 0xAA; B1, B2 have seg 2 = 0xBB; Z_corrupt has seg 2 = 0x00 (compatible with both A and B)
        var dataA = MakeSegmentedBytes(fileSize, segSize, [0x10, 0x20, 0xAA, 0x40, 0x50, 0x60]);
        var dataB = MakeSegmentedBytes(fileSize, segSize, [0x10, 0x20, 0xBB, 0x40, 0x50, 0x60]);
        var dataZ = MakeSegmentedBytes(fileSize, segSize, [0x10, 0x20, 0x00, 0x40, 0x50, 0x60]);

        await File.WriteAllBytesAsync(Path.Combine(dir, "A1.bin"), dataA);
        await File.WriteAllBytesAsync(Path.Combine(dir, "A2.bin"), dataA);
        await File.WriteAllBytesAsync(Path.Combine(dir, "B1.bin"), dataB);
        await File.WriteAllBytesAsync(Path.Combine(dir, "B2.bin"), dataB);
        await File.WriteAllBytesAsync(Path.Combine(dir, "Z_corrupt.bin"), dataZ);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSegmentSizeBytes = segSize,
            QuickCheckSegmentCount = 6,
            DetectSuspectedCorruption = true
        };

        var result = await pipeline.DetectAsync([dir], options);

        var group = Assert.Single(result.Groups);
        Assert.Equal(5, group.Files.Count);

        var a1 = group.Files.Single(f => f.FileName == "A1.bin");
        var a2 = group.Files.Single(f => f.FileName == "A2.bin");
        var b1 = group.Files.Single(f => f.FileName == "B1.bin");
        var b2 = group.Files.Single(f => f.FileName == "B2.bin");
        var z = group.Files.Single(f => f.FileName == "Z_corrupt.bin");

        Assert.Equal(DuplicateMatchKind.ProbableMatch, a1.MatchKind);
        Assert.Equal(a1.SubGroupLabel, a2.SubGroupLabel);
        Assert.Equal(DuplicateMatchKind.ProbableMatch, b1.MatchKind);
        Assert.Equal(b1.SubGroupLabel, b2.SubGroupLabel);
        // MUST NOT be in the same ProbableMatch subgroup!
        Assert.NotEqual(a1.SubGroupLabel, b1.SubGroupLabel);

        Assert.True(z.IsSuspectedCorrupt);
        Assert.Null(z.SubGroupLabel);
        Assert.Equal(5, z.MatchedSegmentCount);
        Assert.Equal(3L * fileSize, group.ReclaimableBytes);

        // Deleting Z_corrupt cleanly splits into TWO independent ProbableMatch groups!
        int nextId = 100;
        var splitGroups = DuplicateGroup.ReevaluateAfterRemoval(
            group,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(dir, "Z_corrupt.bin") },
            detectSuspectedCorruption: true,
            ref nextId);

        Assert.Equal(2, splitGroups.Count);
        Assert.All(splitGroups, g =>
        {
            Assert.Equal(2, g.Files.Count);
            Assert.False(g.HasSuspectedCorruption);
            Assert.True(g.HasProbableMatches);
            Assert.Equal(1L * fileSize, g.ReclaimableBytes);
        });
    }

    // --- 7. Requirement #4: Mutual Corruption -> 0 B Reclaimable & Post-Delete Re-evaluation ---

    [Fact]
    public async Task DetectAsync_QuickCheck_MutualCorruptionHasZeroReclaimableAndUpdatesAfterHealthyKeeperDeleted()
    {
        var dir = Path.Combine(_tempRoot, "mutual_corrupt");
        Directory.CreateDirectory(dir);

        const int fileSize = 200 * 1024;
        const int segSize = 4 * 1024;

        // C1 has zero at seg 2; C2 has zero at seg 4; Healthy has all non-zero
        var healthy = MakeSegmentedBytes(fileSize, segSize, [0x10, 0x20, 0x30, 0x40, 0x50, 0x60]);
        var c1 = MakeSegmentedBytes(fileSize, segSize, [0x10, 0x20, 0x00, 0x40, 0x50, 0x60]);
        var c2 = MakeSegmentedBytes(fileSize, segSize, [0x10, 0x20, 0x30, 0x40, 0x00, 0x60]);

        await File.WriteAllBytesAsync(Path.Combine(dir, "C1.bin"), c1);
        await File.WriteAllBytesAsync(Path.Combine(dir, "C2.bin"), c2);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSegmentSizeBytes = segSize,
            QuickCheckSegmentCount = 6,
            DetectSuspectedCorruption = true
        };

        // Case A: Only C1 and C2 exist -> BOTH flagged corrupt, NO healthy keeper -> Reclaimable MUST be 0 B!
        var mutualResult = await pipeline.DetectAsync([dir], options);
        var mutualGroup = Assert.Single(mutualResult.Groups);
        Assert.Equal(2, mutualGroup.Files.Count);
        Assert.All(mutualGroup.Files, f =>
        {
            Assert.True(f.IsSuspectedCorrupt);
            Assert.Equal(4, f.MatchedSegmentCount);
            Assert.Equal(6, f.TotalSegmentCount);
        });
        Assert.Equal(0L, mutualGroup.ReclaimableBytes);

        // Case B: Add Healthy keeper -> both C1 and C2 now have a healthy compatible keeper -> Reclaimable = 2 * fileSize
        var healthyPath = Path.Combine(dir, "Healthy.bin");
        await File.WriteAllBytesAsync(healthyPath, healthy);
        var withHealthyResult = await pipeline.DetectAsync([dir], options);
        var withHealthyGroup = Assert.Single(withHealthyResult.Groups);
        Assert.Equal(3, withHealthyGroup.Files.Count);
        Assert.Equal(2L * fileSize, withHealthyGroup.ReclaimableBytes);

        // Case C: Delete Healthy keeper -> ReevaluateAfterRemoval drops Reclaimable back to 0 B with zero disk I/O!
        int nextId = 50;
        var afterDelete = DuplicateGroup.ReevaluateAfterRemoval(
            withHealthyGroup,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { healthyPath },
            detectSuspectedCorruption: true,
            ref nextId);
        var remainingGroup = Assert.Single(afterDelete);
        Assert.All(remainingGroup.Files, f => Assert.True(f.IsSuspectedCorrupt));
        Assert.Equal(0L, remainingGroup.ReclaimableBytes);
    }

    // --- 8. Requirement #2: DetectSuspectedCorruption OFF + 0000==0000 Normal Match ---

    [Fact]
    public async Task DetectAsync_QuickCheck_RespectsDetectCorruptionOffAndBothZeroNormalMatch()
    {
        var dir = Path.Combine(_tempRoot, "corrupt_off");
        Directory.CreateDirectory(dir);

        const int fileSize = 200 * 1024;
        const int segSize = 4 * 1024;

        // Pair 1: Both have all-zero at seg 3 -> normal 6/6 ProbableMatch (NOT corrupt even when detection is ON)
        var bothZero = MakeSegmentedBytes(fileSize, segSize, [0x21, 0x22, 0x23, 0x00, 0x25, 0x26]);
        await File.WriteAllBytesAsync(Path.Combine(dir, "bz1.bin"), bothZero);
        await File.WriteAllBytesAsync(Path.Combine(dir, "bz2.bin"), bothZero);

        // Pair 2: Healthy + zero-corrupt at seg 3
        await File.WriteAllBytesAsync(Path.Combine(dir, "ok.bin"), MakeSegmentedBytes(fileSize, segSize, [0x31, 0x32, 0x33, 0x34, 0x35, 0x36]));
        await File.WriteAllBytesAsync(Path.Combine(dir, "bad.bin"), MakeSegmentedBytes(fileSize, segSize, [0x31, 0x32, 0x33, 0x00, 0x35, 0x36]));

        var pipeline = CreatePipeline();
        var optionsOff = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSegmentSizeBytes = segSize,
            QuickCheckSegmentCount = 6,
            DetectSuspectedCorruption = false
        };

        var result = await pipeline.DetectAsync([dir], optionsOff);

        // With DetectSuspectedCorruption OFF, only the 6/6 exact-sample pair survives!
        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.All(group.Files, f =>
        {
            Assert.Equal(DuplicateMatchKind.ProbableMatch, f.MatchKind);
            Assert.False(f.IsSuspectedCorrupt);
            Assert.Equal(6, f.MatchedSegmentCount);
        });
    }

    // --- 9. On-Demand FullCheck on a QuickCheck Group ---

    [Fact]
    public async Task RunFullCheckOnGroupAsync_ConfirmsExactSubsetsAndFiltersMiddleMismatchAndCorrupt()
    {
        var dir = Path.Combine(_tempRoot, "ondemand_fc");
        Directory.CreateDirectory(dir);

        const int fileSize = 200 * 1024;
        const int segSize = 4 * 1024;

        byte[] segs = [0x41, 0x42, 0x43, 0x44, 0x45, 0x46];
        var dataA = MakeSegmentedBytes(fileSize, segSize, segs, baseFill: 0x50);
        // Same sampled segments, different unsampled gap byte -> ProbableMatch initially, filtered by FullCheck!
        var dataAMidDiff = MakeSegmentedBytes(fileSize, segSize, segs, baseFill: 0x77);
        var dataCorrupt = MakeSegmentedBytes(fileSize, segSize, [0x41, 0x42, 0x00, 0x44, 0x45, 0x46], baseFill: 0x50);

        await File.WriteAllBytesAsync(Path.Combine(dir, "a1.bin"), dataA);
        await File.WriteAllBytesAsync(Path.Combine(dir, "a2.bin"), dataA);
        await File.WriteAllBytesAsync(Path.Combine(dir, "a_mid_diff.bin"), dataAMidDiff);
        await File.WriteAllBytesAsync(Path.Combine(dir, "a_corrupt.bin"), dataCorrupt);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSegmentSizeBytes = segSize,
            QuickCheckSegmentCount = 6,
            DetectSuspectedCorruption = true
        };

        var quickResult = await pipeline.DetectAsync([dir], options);
        var quickGroup = Assert.Single(quickResult.Groups);
        Assert.Equal(4, quickGroup.Files.Count);

        var fcResult = await pipeline.RunFullCheckOnGroupAsync(quickGroup, startGroupId: 10, appSettings: options.AppSettings);

        Assert.False(fcResult.WasCancelled);
        var exactGroup = Assert.Single(fcResult.ExactGroups);
        Assert.Equal(DuplicateComparisonMode.FullCheck, exactGroup.ComparisonMode);
        Assert.Equal(2, exactGroup.Files.Count);
        Assert.All(exactGroup.Files, f =>
        {
            Assert.Equal(DuplicateMatchKind.ExactMatch, f.MatchKind);
            Assert.False(f.IsSuspectedCorrupt);
        });
        Assert.True(File.Exists(Path.Combine(dir, "a_mid_diff.bin")));
        Assert.True(File.Exists(Path.Combine(dir, "a_corrupt.bin")));
    }

    [Fact]
    public async Task RunFullCheckOnGroupAsync_DetectsStaleModifiedFileAndSupportsCancellation()
    {
        var dir = Path.Combine(_tempRoot, "ondemand_stale");
        Directory.CreateDirectory(dir);

        const int fileSize = 200 * 1024;
        const int segSize = 4 * 1024;
        var data = MakeSegmentedBytes(fileSize, segSize, [0x42, 0x51, 0x61, 0x71, 0x81, 0x91]);

        var p1 = Path.Combine(dir, "f1.bin");
        var p2 = Path.Combine(dir, "f2.bin");
        await File.WriteAllBytesAsync(p1, data);
        await File.WriteAllBytesAsync(p2, data);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSegmentSizeBytes = segSize,
            QuickCheckSegmentCount = 6
        };

        var quickResult = await pipeline.DetectAsync([dir], options);
        var quickGroup = Assert.Single(quickResult.Groups);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await pipeline.RunFullCheckOnGroupAsync(quickGroup, startGroupId: 10, appSettings: options.AppSettings, cancellationToken: cts.Token);
        Assert.True(cancelled.WasCancelled);

        await File.WriteAllBytesAsync(p2, new byte[fileSize + 100]);
        var staleRes = await pipeline.RunFullCheckOnGroupAsync(quickGroup, startGroupId: 10, appSettings: options.AppSettings);
        Assert.False(staleRes.WasCancelled);
        Assert.Empty(staleRes.ExactGroups);
        Assert.Contains(staleRes.StaleFilePaths, p => string.Equals(p, p2, StringComparison.OrdinalIgnoreCase));
    }

    // --- 10. .NET 11 ZIP Integrity Checker ---

    [Fact]
    public async Task ZipIntegrityChecker_ClassifiesValidCorruptedEncryptedUnsupportedAndCancelled()
    {
        var dir = Path.Combine(_tempRoot, "zipcheck");
        Directory.CreateDirectory(dir);

        var checker = new ZipIntegrityChecker();

        var validZip = Path.Combine(dir, "valid.zip");
        using (var archive = ZipFile.Open(validZip, ZipArchiveMode.Create))
        {
            var e1 = archive.CreateEntry("hello.txt", CompressionLevel.Optimal);
            using (var w = new StreamWriter(e1.Open()))
            {
                await w.WriteAsync(new string('A', 20_000));
            }
            var e2 = archive.CreateEntry("raw.bin", CompressionLevel.NoCompression);
            using (var s = e2.Open())
            {
                var payload = new byte[4096];
                Random.Shared.NextBytes(payload);
                await s.WriteAsync(payload);
            }
        }

        Assert.Equal(ZipIntegrityStatus.Valid, (await checker.CheckAsync(validZip)).Status);

        var crcCorruptZip = Path.Combine(dir, "crc_corrupt.zip");
        var bytes = await File.ReadAllBytesAsync(validZip);
        int rawIdx = FindAscii(bytes, "raw.bin");
        Assert.True(rawIdx > 0);
        bytes[rawIdx + "raw.bin".Length + 100] ^= 0xFF;
        await File.WriteAllBytesAsync(crcCorruptZip, bytes);
        Assert.Equal(ZipIntegrityStatus.Corrupted, (await checker.CheckAsync(crcCorruptZip)).Status);

        var encZip = Path.Combine(dir, "encrypted.zip");
        var encBytes = await File.ReadAllBytesAsync(validZip);
        int cdSig = FindUint32(encBytes, 0x02014B50);
        Assert.True(cdSig >= 0);
        ushort origFlags = BinaryPrimitives.ReadUInt16LittleEndian(encBytes.AsSpan(cdSig + 8, 2));
        BinaryPrimitives.WriteUInt16LittleEndian(encBytes.AsSpan(cdSig + 8, 2), (ushort)(origFlags | 0x0001));
        await File.WriteAllBytesAsync(encZip, encBytes);
        Assert.Equal(ZipIntegrityStatus.CannotInspect, (await checker.CheckAsync(encZip)).Status);

        var unsupZip = Path.Combine(dir, "lzma.zip");
        var unsupBytes = await File.ReadAllBytesAsync(validZip);
        int cdSig2 = FindUint32(unsupBytes, 0x02014B50);
        Assert.True(cdSig2 >= 0);
        BinaryPrimitives.WriteUInt16LittleEndian(unsupBytes.AsSpan(cdSig2 + 10, 2), 14);
        await File.WriteAllBytesAsync(unsupZip, unsupBytes);
        Assert.Equal(ZipIntegrityStatus.CannotInspect, (await checker.CheckAsync(unsupZip)).Status);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(ZipIntegrityStatus.Cancelled, (await checker.CheckAsync(validZip, cancellationToken: cts.Token)).Status);
    }

    private static int FindAscii(byte[] haystack, string needle)
    {
        var n = System.Text.Encoding.ASCII.GetBytes(needle);
        for (int i = 0; i <= haystack.Length - n.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < n.Length; j++)
            {
                if (haystack[i + j] != n[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    private static int FindUint32(byte[] haystack, uint signature)
    {
        for (int i = 0; i <= haystack.Length - 4; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(haystack.AsSpan(i, 4)) == signature)
            {
                return i;
            }
        }
        return -1;
    }

    // --- 11. Deletion Safety Analysis, Permanent Delete Fallback, Executable Check ---

    private sealed class ThrowingRecycleBinProvider : IRecycleBinProvider
    {
        public void MoveToRecycleBin(string localPath) =>
            throw new IOException("File exceeds Recycle Bin size limit.");
    }

    private sealed class FakePermanentDeleteProvider : IPermanentDeleteProvider
    {
        public List<string> DeletedPaths { get; } = [];
        public void DeletePermanently(string path, bool isDirectory) => DeletedPaths.Add(path);
    }

    [Fact]
    public async Task SafeFileOperator_NeverSilentlyFallsBackToPermanentDeleteAndSupportsExplicitOptIn()
    {
        var f1 = Path.Combine(_tempRoot, "huge1.bin");
        await File.WriteAllBytesAsync(f1, new byte[256]);
        var fi = new FileInfo(f1);

        var fakePerm = new FakePermanentDeleteProvider();
        var op = new SafeFileOperator(new ThrowingRecycleBinProvider(), fakePerm);

        var res1 = await op.MoveToRecycleBinAsync([
            new RecycleFileRequest(f1, fi.Length, fi.LastWriteTimeUtc, AllowPermanentDelete: false)
        ]);
        Assert.Equal(RecycleItemStatus.RecycleBinUnavailable, res1.Items[0].Status);
        Assert.Empty(fakePerm.DeletedPaths);

        var res2 = await op.MoveToRecycleBinAsync([
            new RecycleFileRequest(f1, fi.Length, fi.LastWriteTimeUtc, AllowPermanentDelete: true)
        ]);
        Assert.Equal(RecycleItemStatus.PermanentlyDeleted, res2.Items[0].Status);
        Assert.Single(fakePerm.DeletedPaths, f1);
    }

    [Fact]
    public void SafeFileOperator_AnalyzeDeletionSafetyAndExecutableDetection()
    {
        var dirTable = new List<string> { @"C:\Local", @"\\nas\share" };
        var item1 = new DuplicateFileItem(0, "a.bin", 1024, DateTime.UtcNow, StorageType.LocalSsd, false, dirTable);
        var item2 = new DuplicateFileItem(1, "b.bin", 1024, DateTime.UtcNow, StorageType.NetworkSmb, true, dirTable);
        var group = new DuplicateGroup(1, 1024, "abc", [item1, item2], 2, false, DuplicateComparisonMode.QuickCheck);

        var report = SafeFileOperator.AnalyzeDeletionSafety(
            [group],
            new Dictionary<int, IReadOnlySet<DuplicateFileItem>>
            {
                [1] = new HashSet<DuplicateFileItem> { item1, item2 }
            });

        Assert.Equal(1, report.FullGroupDeletionGroupCount);
        Assert.Equal(2, report.UnverifiedRetentionFileCount);
        Assert.Single(report.PermanentDeleteRequiredPaths);
        Assert.Single(report.LocalRecyclePaths);

        Assert.True(SafeFileOperator.IsExecutableOrScriptFile(@"C:\test\setup.exe"));
        Assert.True(SafeFileOperator.IsExecutableOrScriptFile(@"C:\test\run.PS1"));
        Assert.True(SafeFileOperator.IsExecutableOrScriptFile(@"C:\test\script.bat"));
        Assert.False(SafeFileOperator.IsExecutableOrScriptFile(@"C:\test\photo.jpg"));
        Assert.False(SafeFileOperator.IsExecutableOrScriptFile(@"C:\test\archive.zip"));
    }

    // --- 12. Settings Round-Trip & CSV Export Columns ---

    [Fact]
    public void SettingsStore_PreservesUnDupSegmentSettingsAndTargetFolders()
    {
        var settingsPath = Path.Combine(_tempRoot, "settings.json");
        var store = new SettingsStore(settingsPath);

        var s = new AppSettings
        {
            FullCheckUnlimited = true,
            FullCheckThresholdMiB = 512,
            QuickCheckSegmentSizeMiB = 0.5,
            QuickCheckSegmentCount = 12,
            DetectSuspectedCorruption = false,
            DuplicateTargetFolders =
            [
                new DuplicateTargetFolderEntry { Path = @"C:\temp\mod7", IsChecked = true },
                new DuplicateTargetFolderEntry { Path = @"C:\Users\ana\Downloads", IsChecked = false },
                new DuplicateTargetFolderEntry { Path = @"c:\temp\mod7", IsChecked = false }
            ]
        };
        store.Save(s);

        var loaded = store.Load(out var recovered);
        Assert.False(recovered);
        Assert.True(loaded.FullCheckUnlimited);
        Assert.Equal(512, loaded.FullCheckThresholdMiB);
        Assert.Equal(0.5, loaded.QuickCheckSegmentSizeMiB);
        Assert.Equal(12, loaded.QuickCheckSegmentCount);
        Assert.False(loaded.DetectSuspectedCorruption);
        Assert.Equal(2, loaded.DuplicateTargetFolders.Count);
        Assert.Equal(@"C:\temp\mod7", loaded.DuplicateTargetFolders[0].Path);
        Assert.True(loaded.DuplicateTargetFolders[0].IsChecked);
        Assert.Equal(@"C:\Users\ana\Downloads", loaded.DuplicateTargetFolders[1].Path);
        Assert.False(loaded.DuplicateTargetFolders[1].IsChecked);

        // Clamping check
        var outOfRange = new AppSettings
        {
            FullCheckThresholdMiB = 999_999,
            QuickCheckSegmentSizeMiB = 0.001,
            QuickCheckSegmentCount = 1
        };
        store.Save(outOfRange);
        Assert.Equal(AppSettings.MaxFullCheckThresholdMiB, outOfRange.FullCheckThresholdMiB);
        Assert.Equal(AppSettings.MinQuickCheckSegmentSizeMiB, outOfRange.QuickCheckSegmentSizeMiB);
        Assert.Equal(AppSettings.MinQuickCheckSegmentCount, outOfRange.QuickCheckSegmentCount);
    }

    [Fact]
    public async Task CsvExporter_IncludesUnDupAndMatchedSegmentsColumns()
    {
        var dirTable = new List<string> { _tempRoot };
        var item = new DuplicateFileItem(0, "clip.zip", 2048, DateTime.UtcNow, StorageType.LocalSsd, false, dirTable)
        {
            MatchKind = DuplicateMatchKind.CandidateOnly,
            MatchedSegmentCount = 9,
            TotalSegmentCount = 10,
            IsSuspectedCorrupt = true,
            ZipIntegrityStatus = ZipIntegrityStatus.Corrupted
        };
        var group = new DuplicateGroup(1, 2048, "deadbeef1234", [item], 1, false, DuplicateComparisonMode.QuickCheck, reclaimableBytesOverride: 2048);
        var res = new DuplicateDetectionResult([group], dirTable, 1, 2048, 0, 1, [], TimeSpan.FromSeconds(1), false, false);

        var csvPath = Path.Combine(_tempRoot, "out.csv");
        await CsvExporter.ExportDuplicatesAsync(res, csvPath);

        var text = await File.ReadAllTextAsync(csvPath);
        Assert.Contains("GroupId,ComparisonMode,HashHex,FileSizeBytes,GroupFileCount,DistinctPhysicalCount,ReclaimableBytes,MatchKind,SubGroup,MatchedSegments,IsSuspectedCorrupt,ZipIntegrityStatus", text);
        Assert.Contains("1,QuickCheck,deadbeef1234,2048,1,1,2048,CandidateOnly,,9/10,true,Corrupted", text);
    }
}
