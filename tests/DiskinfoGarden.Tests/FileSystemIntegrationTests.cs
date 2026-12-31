using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskinfoGarden.Core.Analysis;
using DiskinfoGarden.Core.Duplicates;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Models;
using Xunit;

namespace DiskinfoGarden.Tests;

public sealed class FileSystemIntegrationTests : IDisposable
{
    private readonly string _tempRoot;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    public FileSystemIntegrationTests()
    {
        _tempRoot = Path.Combine(AppContext.BaseDirectory, "_itest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            // Remove any junctions first before recursive delete
            var junctionPath = Path.Combine(_tempRoot, "LoopJunction");
            if (Directory.Exists(junctionPath))
            {
                Directory.Delete(junctionPath, recursive: false);
            }

            var extRoot = LongPathHelper.ToExtendedLengthPath(_tempRoot);
            if (Directory.Exists(extRoot))
            {
                Directory.Delete(extRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public async Task ScannerAndAnalyzer_HandleLongPathsOver260Chars()
    {
        var current = _tempRoot;
        for (int i = 0; i < 12; i++)
        {
            current = Path.Combine(current, $"very_long_segment_number_{i:D2}_abcdefghij");
        }

        Assert.True(current.Length > 280);
        Directory.CreateDirectory(LongPathHelper.ToExtendedLengthPath(current));

        var deepFile = Path.Combine(current, "deep_payload.bin");
        await File.WriteAllBytesAsync(LongPathHelper.ToExtendedLengthPath(deepFile), new byte[2048]);

        var result = await new DiskUsageAnalyzer().AnalyzeAsync(_tempRoot);
        Assert.Equal(2048, result.ScannedBytes);
        Assert.Equal(1, result.ScannedFileCount);
    }

    [Fact]
    public async Task Scanner_SkipsJunctionLoopWithoutInfiniteRecursionOrDoubleCounting()
    {
        var realDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "RealData")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(realDir, "sample.bin"), new byte[4096]);

        var junctionPath = Path.Combine(_tempRoot, "LoopJunction");
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{_tempRoot}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi)!;
        var errOut = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, $"mklink /J failed (exit {proc.ExitCode}): {errOut}");

        var result = await new DiskUsageAnalyzer().AnalyzeAsync(_tempRoot);

        Assert.Equal(4096, result.ScannedBytes);
        Assert.Equal(1, result.ScannedFileCount);
        Assert.Contains(result.Issues, i => i.Kind == ScanIssueKind.ReparsePoint);
    }

    [Fact]
    public async Task DuplicatePipeline_IdentifiesHardLinksAsSinglePhysicalEntity()
    {
        var original = Path.Combine(_tempRoot, "original.bin");
        var hardLink = Path.Combine(_tempRoot, "hardlink.bin");

        var payload = new byte[4096];
        new Random(99).NextBytes(payload);
        await File.WriteAllBytesAsync(original, payload);

        bool linked = CreateHardLinkW(hardLink, original, IntPtr.Zero);
        int win32Err = Marshal.GetLastWin32Error();
        Assert.True(linked, $"Failed to create NTFS hard link (Win32 error {win32Err}).");

        var result = await new DuplicateDetectionPipeline().DetectAsync([_tempRoot]);

        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.True(group.HasHardLinks);
        Assert.Equal(1, group.DistinctPhysicalCount);
        Assert.Equal(0, group.ReclaimableBytes);
        Assert.All(group.Files, f => Assert.True(f.IsHardLinkMember));
    }

    [Fact]
    public async Task DuplicatePipeline_SkipsExclusivelyLockedFilesGracefully()
    {
        var f1 = Path.Combine(_tempRoot, "lock1.bin");
        var f2 = Path.Combine(_tempRoot, "lock2.bin");
        var payload = new byte[4096];
        new Random(123).NextBytes(payload);
        await File.WriteAllBytesAsync(f1, payload);
        await File.WriteAllBytesAsync(f2, payload);

        using var lockStream = new FileStream(f1, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = await new DuplicateDetectionPipeline().DetectAsync([_tempRoot]);

        Assert.Empty(result.Groups);
        Assert.Contains(result.Issues, i => i.Kind == ScanIssueKind.Locked);
    }

    [Fact]
    public async Task Analyzer_StopsPromptlyOnCancellation()
    {
        for (int d = 0; d < 20; d++)
        {
            var sub = Directory.CreateDirectory(Path.Combine(_tempRoot, $"dir_{d:D2}")).FullName;
            for (int f = 0; f < 10; f++)
            {
                await File.WriteAllBytesAsync(Path.Combine(sub, $"f_{f:D2}.bin"), new byte[128]);
            }
        }

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var sw = Stopwatch.StartNew();
        var result = await new DiskUsageAnalyzer().AnalyzeAsync(_tempRoot, cancellationToken: cts.Token);
        sw.Stop();

        Assert.True(result.WasCancelled);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Cancellation took {sw.ElapsedMilliseconds}ms");
    }
}
