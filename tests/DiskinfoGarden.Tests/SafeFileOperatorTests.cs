using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Operations;
using Xunit;

namespace DiskinfoGarden.Tests;

public sealed class SafeFileOperatorTests : IDisposable
{
    private readonly string _tempRoot;

    public SafeFileOperatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DiskinfoGarden_SafeOpTests_" + Guid.NewGuid().ToString("N"));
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

    private sealed class FakeRecycleBinProvider : IRecycleBinProvider
    {
        public List<string> RecycledPaths { get; } = [];
        public void MoveToRecycleBin(string localPath) => RecycledPaths.Add(localPath);
    }

    [Fact]
    public async Task MoveDuplicatesToRecycleBinAsync_BlocksSelectingAllCopiesInGroup()
    {
        var f1 = Path.Combine(_tempRoot, "a.bin");
        var f2 = Path.Combine(_tempRoot, "b.bin");
        await File.WriteAllBytesAsync(f1, new byte[128]);
        await File.WriteAllBytesAsync(f2, new byte[128]);

        var dirTable = new List<string> { _tempRoot };
        var fi1 = new FileInfo(f1);
        var fi2 = new FileInfo(f2);
        var item1 = new DuplicateFileItem(0, "a.bin", fi1.Length, fi1.LastWriteTimeUtc, StorageType.LocalSsd, false, dirTable);
        var item2 = new DuplicateFileItem(0, "b.bin", fi2.Length, fi2.LastWriteTimeUtc, StorageType.LocalSsd, false, dirTable);

        var group = new DuplicateGroup(1, 128, "abc", [item1, item2], distinctPhysicalCount: 2, hasHardLinks: false);

        Assert.False(SafeFileOperator.CanSafelySelectForRemoval(group, new HashSet<DuplicateFileItem> { item1, item2 }));
        Assert.True(SafeFileOperator.CanSafelySelectForRemoval(group, new HashSet<DuplicateFileItem> { item1 }));

        var fakeProvider = new FakeRecycleBinProvider();
        var op = new SafeFileOperator(fakeProvider);

        var batch = await op.MoveDuplicatesToRecycleBinAsync(
            [group],
            new Dictionary<int, IReadOnlySet<DuplicateFileItem>>
            {
                [1] = new HashSet<DuplicateFileItem> { item1, item2 }
            });

        Assert.Empty(fakeProvider.RecycledPaths);
        Assert.All(batch.Items, r => Assert.Equal(RecycleItemStatus.RejectedLastCopyGuard, r.Status));
    }

    [Fact]
    public async Task MoveToRecycleBinAsync_DetectsToctouSizeAndTimestampChanges()
    {
        var filePath = Path.Combine(_tempRoot, "mutable.bin");
        await File.WriteAllBytesAsync(filePath, new byte[500]);
        var originalInfo = new FileInfo(filePath);
        var expectedSize = originalInfo.Length;
        var expectedMtime = originalInfo.LastWriteTimeUtc;

        // Modify file after scan!
        await File.WriteAllBytesAsync(filePath, new byte[600]);

        var fakeProvider = new FakeRecycleBinProvider();
        var op = new SafeFileOperator(fakeProvider);

        var result = await op.MoveToRecycleBinAsync([
            new RecycleFileRequest(filePath, expectedSize, expectedMtime)
        ]);

        Assert.Empty(fakeProvider.RecycledPaths);
        var item = Assert.Single(result.Items);
        Assert.Equal(RecycleItemStatus.SkippedModifiedToctou, item.Status);
    }

    [Fact]
    public async Task MoveToRecycleBinAsync_RejectsUncNetworkPaths()
    {
        var fakeProvider = new FakeRecycleBinProvider();
        var op = new SafeFileOperator(fakeProvider);

        var result = await op.MoveToRecycleBinAsync([
            new RecycleFileRequest(@"\\nas-server\shared\important.docx", 1024, DateTime.UtcNow)
        ]);

        Assert.Empty(fakeProvider.RecycledPaths);
        var item = Assert.Single(result.Items);
        Assert.Equal(RecycleItemStatus.RejectedNetworkPath, item.Status);
    }

    [Fact]
    public async Task MoveToRecycleBinAsync_RecyclesValidUnmodifiedLocalFile()
    {
        var filePath = Path.Combine(_tempRoot, "valid.bin");
        await File.WriteAllBytesAsync(filePath, new byte[256]);
        var info = new FileInfo(filePath);

        var fakeProvider = new FakeRecycleBinProvider();
        var op = new SafeFileOperator(fakeProvider);

        var result = await op.MoveToRecycleBinAsync([
            new RecycleFileRequest(filePath, info.Length, info.LastWriteTimeUtc)
        ]);

        Assert.Single(fakeProvider.RecycledPaths);
        Assert.Equal(RecycleItemStatus.Recycled, result.Items[0].Status);
    }
}
