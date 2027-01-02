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

    private static byte[] MakePatternBytes(int size, byte headByte, byte midByte, byte tailByte, int sampleLen)
    {
        var data = new byte[size];
        Array.Fill(data, midByte);
        for (int i = 0; i < Math.Min(sampleLen, size); i++)
        {
            data[i] = headByte;
        }
        int tailStart = Math.Max(0, size - sampleLen);
        for (int i = tailStart; i < size; i++)
        {
            data[i] = tailByte;
        }
        return data;
    }

    // --- 1. Mode Resolution (U-01 ~ U-05, U-14, U-15) ---

    [Fact]
    public void ResolveComparisonMode_RespectsThresholdSampleSizeAndUnlimited()
    {
        long threshold = 100L * 1024 * 1024; // 100 MiB
        long sample = 5L * 1024 * 1024;      // 5 MiB

        // L < T -> FullCheck
        Assert.Equal(DuplicateComparisonMode.FullCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(50L * 1024 * 1024, false, threshold, sample));
        // L == T -> FullCheck
        Assert.Equal(DuplicateComparisonMode.FullCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(threshold, false, threshold, sample));
        // L > T and L > 2*S -> QuickCheck
        Assert.Equal(DuplicateComparisonMode.QuickCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(threshold + 1, false, threshold, sample));

        // T = 0, S = 5 MiB: L <= 2*S -> FullCheck; L > 2*S -> QuickCheck
        Assert.Equal(DuplicateComparisonMode.FullCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(2 * sample, false, 0, sample));
        Assert.Equal(DuplicateComparisonMode.QuickCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(2 * sample + 1, false, 0, sample));

        // Unlimited -> always FullCheck even for multi-GiB
        Assert.Equal(DuplicateComparisonMode.FullCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(50L * 1024 * 1024 * 1024, true, threshold, sample));

        // 64-bit overflow guard: very large S should not overflow 2*S
        Assert.Equal(DuplicateComparisonMode.FullCheck,
            DuplicateDetectionOptions.ResolveComparisonMode(long.MaxValue, false, 0, long.MaxValue / 2 + 10));
    }

    // --- 2. FullCheck Behavior (U-06, U-07, U-13, U-19) ---

    [Fact]
    public async Task DetectAsync_FullCheck_DetectsMiddleMismatchAndIgnoresZeroBytesAndDoesNotFlagTailZeroAsCorrupt()
    {
        var dir = Path.Combine(_tempRoot, "fullcheck");
        Directory.CreateDirectory(dir);

        // 0-byte files must always be excluded
        await File.WriteAllBytesAsync(Path.Combine(dir, "empty1.bin"), []);
        await File.WriteAllBytesAsync(Path.Combine(dir, "empty2.bin"), []);

        // Same head + same all-zero tail, identical full content -> FullCheck ExactMatch, NOT SuspectedCorrupt
        var zeroTailData = MakePatternBytes(32 * 1024, headByte: 0xAA, midByte: 0xBB, tailByte: 0x00, sampleLen: 4096);
        await File.WriteAllBytesAsync(Path.Combine(dir, "same1.bin"), zeroTailData);
        await File.WriteAllBytesAsync(Path.Combine(dir, "same2.bin"), zeroTailData);

        // Same head + same tail, different middle byte -> excluded in FullCheck!
        var midDiffData = (byte[])zeroTailData.Clone();
        midDiffData[16 * 1024] = 0xCC;
        await File.WriteAllBytesAsync(Path.Combine(dir, "mid_diff.bin"), midDiffData);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckUnlimited = false,
            FullCheckThresholdBytes = 1024 * 1024, // 1 MiB -> all files are FullCheck
            QuickCheckSampleSizeBytes = 4096,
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

    // --- 3. QuickCheck Behavior, Suspected Corruption, Reclaimable Formula, Sorting (U-08 ~ U-12, U-16 ~ U-18) ---

    [Fact]
    public async Task DetectAsync_QuickCheck_ClassifiesProbableCandidateCorruptAndComputesExactReclaimable()
    {
        var dir = Path.Combine(_tempRoot, "quickcheck");
        Directory.CreateDirectory(dir);

        const int fileSize = 200 * 1024; // 200 KiB
        const int sampleSize = 16 * 1024; // 16 KiB (2*S = 32 KiB < 200 KiB)

        // Exact scenario from confirmed design:
        // Same size, same head (0x11):
        // - A & A_copy: tail 0x22 (ProbableMatch subgroup A -> keep 1, reclaim 1)
        // - B & B_copy: tail 0x33 (ProbableMatch subgroup B -> keep 1, reclaim 1)
        // - C: tail 0x44 (CandidateOnly -> keep 1, reclaim 0)
        // - D: tail 0x00 (all-zero tail with non-zero peers -> SuspectedCorrupt -> reclaim 1)
        // Total reclaimable = 3 * fileSize
        await File.WriteAllBytesAsync(Path.Combine(dir, "A.dat"), MakePatternBytes(fileSize, 0x11, 0x55, 0x22, sampleSize));
        await File.WriteAllBytesAsync(Path.Combine(dir, "A_copy.dat"), MakePatternBytes(fileSize, 0x11, 0x66, 0x22, sampleSize)); // diff middle intentionally!
        await File.WriteAllBytesAsync(Path.Combine(dir, "B.dat"), MakePatternBytes(fileSize, 0x11, 0x55, 0x33, sampleSize));
        await File.WriteAllBytesAsync(Path.Combine(dir, "B_copy.dat"), MakePatternBytes(fileSize, 0x11, 0x55, 0x33, sampleSize));
        await File.WriteAllBytesAsync(Path.Combine(dir, "C.dat"), MakePatternBytes(fileSize, 0x11, 0x55, 0x44, sampleSize));
        await File.WriteAllBytesAsync(Path.Combine(dir, "D_corrupt.dat"), MakePatternBytes(fileSize, 0x11, 0x55, 0x00, sampleSize));

        // Unique head (0x99) -> must be dropped after head stage and NOT appear in any group
        await File.WriteAllBytesAsync(Path.Combine(dir, "Z_unique_head.dat"), MakePatternBytes(fileSize, 0x99, 0x55, 0x22, sampleSize));

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckUnlimited = false,
            FullCheckThresholdBytes = 64 * 1024, // 64 KiB < 200 KiB -> QuickCheck
            QuickCheckSampleSizeBytes = sampleSize,
            DetectSuspectedCorruption = true
        };

        var result = await pipeline.DetectAsync([dir], options);

        var group = Assert.Single(result.Groups);
        Assert.Equal(DuplicateComparisonMode.QuickCheck, group.ComparisonMode);
        Assert.Equal(6, group.Files.Count);
        Assert.True(group.HasProbableMatches);
        Assert.True(group.HasSuspectedCorruption);
        Assert.Equal(3L * fileSize, group.ReclaimableBytes);

        var itemA = group.Files.Single(f => f.FileName == "A.dat");
        var itemACopy = group.Files.Single(f => f.FileName == "A_copy.dat");
        var itemB = group.Files.Single(f => f.FileName == "B.dat");
        var itemBCopy = group.Files.Single(f => f.FileName == "B_copy.dat");
        var itemC = group.Files.Single(f => f.FileName == "C.dat");
        var itemD = group.Files.Single(f => f.FileName == "D_corrupt.dat");

        Assert.Equal(DuplicateMatchKind.ProbableMatch, itemA.MatchKind);
        Assert.Equal(itemA.SubGroupLabel, itemACopy.SubGroupLabel);
        Assert.Equal(DuplicateMatchKind.ProbableMatch, itemB.MatchKind);
        Assert.Equal(itemB.SubGroupLabel, itemBCopy.SubGroupLabel);
        Assert.NotEqual(itemA.SubGroupLabel, itemB.SubGroupLabel);

        Assert.Equal(DuplicateMatchKind.CandidateOnly, itemC.MatchKind);
        Assert.False(itemC.IsSuspectedCorrupt);

        Assert.Equal(DuplicateMatchKind.CandidateOnly, itemD.MatchKind);
        Assert.True(itemD.IsTailAllZero);
        Assert.True(itemD.IsSuspectedCorrupt);
    }

    [Fact]
    public async Task DetectAsync_QuickCheck_MultipleCorruptAllZeroFilesBothCountAsReclaimable()
    {
        var dir = Path.Combine(_tempRoot, "multi_corrupt");
        Directory.CreateDirectory(dir);

        const int fileSize = 160 * 1024;
        const int sampleSize = 16 * 1024;

        // Normal A (non-zero tail) + Corrupt B (all-zero tail) + Corrupt C (all-zero tail)
        // B and C both have IsSuspectedCorrupt = true -> BOTH count as reclaimable (2 * fileSize)
        await File.WriteAllBytesAsync(Path.Combine(dir, "A_normal.bin"), MakePatternBytes(fileSize, 0x22, 0x10, 0x77, sampleSize));
        await File.WriteAllBytesAsync(Path.Combine(dir, "B_corrupt.bin"), MakePatternBytes(fileSize, 0x22, 0x10, 0x00, sampleSize));
        await File.WriteAllBytesAsync(Path.Combine(dir, "C_corrupt.bin"), MakePatternBytes(fileSize, 0x22, 0x10, 0x00, sampleSize));

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSampleSizeBytes = sampleSize,
            DetectSuspectedCorruption = true
        };

        var result = await pipeline.DetectAsync([dir], options);

        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count(f => f.IsSuspectedCorrupt));
        Assert.Equal(2L * fileSize, group.ReclaimableBytes);

        // Post-delete re-evaluation: if normal file A is deleted, remaining B & C BOTH have all-zero tail
        // -> no non-zero peer remains, so IsSuspectedCorrupt must be cleared to false!
        var normalPath = Path.Combine(dir, "A_normal.bin");
        var reevaluated = DuplicateGroup.ReevaluateAfterRemoval(
            group,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normalPath },
            detectSuspectedCorruption: true);

        Assert.NotNull(reevaluated);
        Assert.Equal(2, reevaluated!.Files.Count);
        Assert.False(reevaluated.HasSuspectedCorruption);
        Assert.All(reevaluated.Files, f => Assert.False(f.IsSuspectedCorrupt));
        // Now B & C form a non-corrupt ProbableMatch pair -> reclaimable is 1 * fileSize
        Assert.Equal(1L * fileSize, reevaluated.ReclaimableBytes);

        // Removing another file leaves only 1 -> group dissolves (returns null)
        var dissolved = DuplicateGroup.ReevaluateAfterRemoval(
            reevaluated,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(dir, "B_corrupt.bin") },
            detectSuspectedCorruption: true);
        Assert.Null(dissolved);
    }

    [Fact]
    public async Task DetectAsync_QuickCheck_TailWithSingleNonZeroByteIsNotCorruptAndAllZeroPeersAreNotCorrupt()
    {
        var dir = Path.Combine(_tempRoot, "tail_edge");
        Directory.CreateDirectory(dir);

        const int fileSize = 160 * 1024;
        const int sampleSize = 16 * 1024;

        // Group 1 (head 0x31): both files have all-zero tails -> neither is SuspectedCorrupt
        await File.WriteAllBytesAsync(Path.Combine(dir, "both_zero_1.bin"), MakePatternBytes(fileSize, 0x31, 0x10, 0x00, sampleSize));
        await File.WriteAllBytesAsync(Path.Combine(dir, "both_zero_2.bin"), MakePatternBytes(fileSize, 0x31, 0x10, 0x00, sampleSize));

        // Group 2 (head 0x32): one normal tail, one tail with a single 0x01 byte -> NOT SuspectedCorrupt
        var almostZero = MakePatternBytes(fileSize, 0x32, 0x10, 0x00, sampleSize);
        almostZero[fileSize - 10] = 0x01;
        await File.WriteAllBytesAsync(Path.Combine(dir, "normal_2.bin"), MakePatternBytes(fileSize, 0x32, 0x10, 0x55, sampleSize));
        await File.WriteAllBytesAsync(Path.Combine(dir, "almost_zero_2.bin"), almostZero);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSampleSizeBytes = sampleSize,
            DetectSuspectedCorruption = true
        };

        var result = await pipeline.DetectAsync([dir], options);

        Assert.Equal(2, result.Groups.Count);
        Assert.All(result.Groups, g => Assert.False(g.HasSuspectedCorruption));
    }

    // --- 4. On-Demand FullCheck on a QuickCheck Group (U-21, U-22, U-31, U-32) ---

    [Fact]
    public async Task RunFullCheckOnGroupAsync_ConfirmsExactSubsetsAndFiltersMiddleMismatchAndCorrupt()
    {
        var dir = Path.Combine(_tempRoot, "ondemand_fc");
        Directory.CreateDirectory(dir);

        const int fileSize = 160 * 1024;
        const int sampleSize = 16 * 1024;

        var dataA = MakePatternBytes(fileSize, 0x41, 0x50, 0x60, sampleSize);
        var dataAMidDiff = (byte[])dataA.Clone();
        dataAMidDiff[fileSize / 2] = 0x99; // same head & tail, different middle
        var dataCorrupt = MakePatternBytes(fileSize, 0x41, 0x50, 0x00, sampleSize);

        await File.WriteAllBytesAsync(Path.Combine(dir, "a1.bin"), dataA);
        await File.WriteAllBytesAsync(Path.Combine(dir, "a2.bin"), dataA);
        await File.WriteAllBytesAsync(Path.Combine(dir, "a_mid_diff.bin"), dataAMidDiff);
        await File.WriteAllBytesAsync(Path.Combine(dir, "a_corrupt.bin"), dataCorrupt);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSampleSizeBytes = sampleSize,
            DetectSuspectedCorruption = true
        };

        var quickResult = await pipeline.DetectAsync([dir], options);
        var quickGroup = Assert.Single(quickResult.Groups);
        Assert.Equal(DuplicateComparisonMode.QuickCheck, quickGroup.ComparisonMode);
        Assert.Equal(4, quickGroup.Files.Count);

        // Now run FullCheck on this single QuickCheck group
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
        // Real non-matching files must still exist on disk!
        Assert.True(File.Exists(Path.Combine(dir, "a_mid_diff.bin")));
        Assert.True(File.Exists(Path.Combine(dir, "a_corrupt.bin")));
    }

    [Fact]
    public async Task RunFullCheckOnGroupAsync_DetectsStaleModifiedFileAndSupportsCancellation()
    {
        var dir = Path.Combine(_tempRoot, "ondemand_stale");
        Directory.CreateDirectory(dir);

        const int fileSize = 160 * 1024;
        const int sampleSize = 16 * 1024;
        var data = MakePatternBytes(fileSize, 0x42, 0x51, 0x61, sampleSize);

        var p1 = Path.Combine(dir, "f1.bin");
        var p2 = Path.Combine(dir, "f2.bin");
        await File.WriteAllBytesAsync(p1, data);
        await File.WriteAllBytesAsync(p2, data);

        var pipeline = CreatePipeline();
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = 1,
            FullCheckThresholdBytes = 64 * 1024,
            QuickCheckSampleSizeBytes = sampleSize
        };

        var quickResult = await pipeline.DetectAsync([dir], options);
        var quickGroup = Assert.Single(quickResult.Groups);

        // Test immediate cancellation
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await pipeline.RunFullCheckOnGroupAsync(quickGroup, startGroupId: 10, appSettings: options.AppSettings, cancellationToken: cts.Token);
        Assert.True(cancelled.WasCancelled);

        // Modify p2 size after QuickCheck -> detected as stale!
        await File.WriteAllBytesAsync(p2, new byte[fileSize + 100]);
        var staleRes = await pipeline.RunFullCheckOnGroupAsync(quickGroup, startGroupId: 10, appSettings: options.AppSettings);
        Assert.False(staleRes.WasCancelled);
        Assert.Empty(staleRes.ExactGroups);
        Assert.Contains(staleRes.StaleFilePaths, p => string.Equals(p, p2, StringComparison.OrdinalIgnoreCase));
    }

    // --- 5. .NET 11 ZIP Integrity Checker (U-24 ~ U-27) ---

    [Fact]
    public async Task ZipIntegrityChecker_ClassifiesValidCorruptedEncryptedUnsupportedAndCancelled()
    {
        var dir = Path.Combine(_tempRoot, "zipcheck");
        Directory.CreateDirectory(dir);

        var checker = new ZipIntegrityChecker();

        // 1. Valid ZIP (Deflate + Stored entries)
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

        var validRes = await checker.CheckAsync(validZip);
        Assert.Equal(ZipIntegrityStatus.Valid, validRes.Status);

        // 2. CRC-corrupted ZIP (flip a byte inside the Stored entry payload -> .NET 11 CRC-32 catches it!)
        var crcCorruptZip = Path.Combine(dir, "crc_corrupt.zip");
        var bytes = await File.ReadAllBytesAsync(validZip);
        // Flip a byte near the stored entry payload (find "raw.bin" local header and flip byte after name)
        int rawIdx = FindAscii(bytes, "raw.bin");
        Assert.True(rawIdx > 0);
        bytes[rawIdx + "raw.bin".Length + 100] ^= 0xFF;
        await File.WriteAllBytesAsync(crcCorruptZip, bytes);

        var corruptRes = await checker.CheckAsync(crcCorruptZip);
        Assert.Equal(ZipIntegrityStatus.Corrupted, corruptRes.Status);

        // 3. Encrypted flag (bit 0 set in Central Directory header) -> CannotInspect (NOT Corrupted)
        var encZip = Path.Combine(dir, "encrypted.zip");
        var encBytes = await File.ReadAllBytesAsync(validZip);
        int cdSig = FindUint32(encBytes, 0x02014B50);
        Assert.True(cdSig >= 0);
        ushort origFlags = BinaryPrimitives.ReadUInt16LittleEndian(encBytes.AsSpan(cdSig + 8, 2));
        BinaryPrimitives.WriteUInt16LittleEndian(encBytes.AsSpan(cdSig + 8, 2), (ushort)(origFlags | 0x0001));
        await File.WriteAllBytesAsync(encZip, encBytes);

        var encRes = await checker.CheckAsync(encZip);
        Assert.Equal(ZipIntegrityStatus.CannotInspect, encRes.Status);

        // 4. Unsupported compression method (e.g., 9 = Deflate64 / 14 = LZMA) -> CannotInspect
        var unsupZip = Path.Combine(dir, "lzma.zip");
        var unsupBytes = await File.ReadAllBytesAsync(validZip);
        int cdSig2 = FindUint32(unsupBytes, 0x02014B50);
        Assert.True(cdSig2 >= 0);
        BinaryPrimitives.WriteUInt16LittleEndian(unsupBytes.AsSpan(cdSig2 + 10, 2), 14);
        await File.WriteAllBytesAsync(unsupZip, unsupBytes);

        var unsupRes = await checker.CheckAsync(unsupZip);
        Assert.Equal(ZipIntegrityStatus.CannotInspect, unsupRes.Status);

        // 5. Cancelled
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelRes = await checker.CheckAsync(validZip, cancellationToken: cts.Token);
        Assert.Equal(ZipIntegrityStatus.Cancelled, cancelRes.Status);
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

    // --- 6. Deletion Safety Analysis, Permanent Delete Fallback, Executable Check (U-23, U-28, U-29) ---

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

        // Attempt 1: Recycle Bin only -> MUST return RecycleBinUnavailable and NEVER call permanent delete!
        var res1 = await op.MoveToRecycleBinAsync([
            new RecycleFileRequest(f1, fi.Length, fi.LastWriteTimeUtc, AllowPermanentDelete: false)
        ]);
        Assert.Equal(RecycleItemStatus.RecycleBinUnavailable, res1.Items[0].Status);
        Assert.Empty(fakePerm.DeletedPaths);

        // Attempt 2: Explicit user confirmation (AllowPermanentDelete: true) -> invokes permanent delete provider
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

    // --- 7. Settings Round-Trip & CSV Export Columns (U-33, U-34) ---

    [Fact]
    public void SettingsStore_PreservesUnDupFiniteValuesWhenUnlimitedToggled()
    {
        var settingsPath = Path.Combine(_tempRoot, "settings.json");
        var store = new SettingsStore(settingsPath);

        var s = new AppSettings
        {
            FullCheckUnlimited = true,
            FullCheckThresholdMiB = 512,
            QuickCheckSampleSizeMiB = 12,
            DetectSuspectedCorruption = false,
            DuplicateTargetFolders =
            [
                new DuplicateTargetFolderEntry { Path = @"C:\temp\mod7", IsChecked = true },
                new DuplicateTargetFolderEntry { Path = @"C:\Users\ana\Downloads", IsChecked = false },
                new DuplicateTargetFolderEntry { Path = @"c:\temp\mod7", IsChecked = false } // case-insensitive duplicate should be deduped
            ]
        };
        store.Save(s);

        var loaded = store.Load(out var recovered);
        Assert.False(recovered);
        Assert.True(loaded.FullCheckUnlimited);
        Assert.Equal(512, loaded.FullCheckThresholdMiB);
        Assert.Equal(12, loaded.QuickCheckSampleSizeMiB);
        Assert.False(loaded.DetectSuspectedCorruption);
        Assert.Equal(2, loaded.DuplicateTargetFolders.Count);
        Assert.Equal(@"C:\temp\mod7", loaded.DuplicateTargetFolders[0].Path);
        Assert.True(loaded.DuplicateTargetFolders[0].IsChecked);
        Assert.Equal(@"C:\Users\ana\Downloads", loaded.DuplicateTargetFolders[1].Path);
        Assert.False(loaded.DuplicateTargetFolders[1].IsChecked);

        // Clamping check via Save + Load
        var outOfRange = new AppSettings
        {
            FullCheckThresholdMiB = 999_999,
            QuickCheckSampleSizeMiB = 0
        };
        store.Save(outOfRange);
        Assert.Equal(AppSettings.MaxFullCheckThresholdMiB, outOfRange.FullCheckThresholdMiB);
        Assert.Equal(AppSettings.MinQuickCheckSampleSizeMiB, outOfRange.QuickCheckSampleSizeMiB);
    }

    [Fact]
    public async Task CsvExporter_IncludesUnDupColumns()
    {
        var dirTable = new List<string> { _tempRoot };
        var item = new DuplicateFileItem(0, "clip.zip", 2048, DateTime.UtcNow, StorageType.LocalSsd, false, dirTable)
        {
            MatchKind = DuplicateMatchKind.ProbableMatch,
            SubGroupLabel = "A",
            IsSuspectedCorrupt = true,
            ZipIntegrityStatus = ZipIntegrityStatus.Corrupted
        };
        var group = new DuplicateGroup(1, 2048, "deadbeef1234", [item], 1, false, DuplicateComparisonMode.QuickCheck);
        var res = new DuplicateDetectionResult([group], dirTable, 1, 2048, 0, 1, [], TimeSpan.FromSeconds(1), false, false);

        var csvPath = Path.Combine(_tempRoot, "out.csv");
        await CsvExporter.ExportDuplicatesAsync(res, csvPath);

        var text = await File.ReadAllTextAsync(csvPath);
        Assert.Contains("GroupId,ComparisonMode,HashHex,FileSizeBytes,GroupFileCount,DistinctPhysicalCount,ReclaimableBytes,MatchKind,SubGroup,IsSuspectedCorrupt,ZipIntegrityStatus", text);
        Assert.Contains("1,QuickCheck,deadbeef1234,2048,1,1,2048,ProbableMatch,A,true,Corrupted", text);
    }
}
