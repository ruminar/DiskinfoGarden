namespace DiskinfoGarden.Core.Models;

public readonly record struct FilePhysicalId(uint VolumeSerialNumber, ulong FileIndex);

public sealed class DuplicateFileItem
{
    public int DirectoryId { get; }
    public string FileName { get; }
    public long Size { get; }
    public DateTime LastWriteTimeUtc { get; }
    public StorageType StorageType { get; }
    public bool IsNetwork { get; }
    public int HardLinkGroupId { get; set; }
    public bool IsHardLinkMember { get; set; }
    public FilePhysicalId? PhysicalId { get; set; }

    private readonly IReadOnlyList<string> _directoryTable;

    public DuplicateFileItem(
        int directoryId,
        string fileName,
        long size,
        DateTime lastWriteTimeUtc,
        StorageType storageType,
        bool isNetwork,
        IReadOnlyList<string> directoryTable)
    {
        DirectoryId = directoryId;
        FileName = fileName;
        Size = size;
        LastWriteTimeUtc = lastWriteTimeUtc;
        StorageType = storageType;
        IsNetwork = isNetwork;
        _directoryTable = directoryTable;
    }

    public string DirectoryPath => _directoryTable[DirectoryId];

    public string GetFullPath() => Path.Combine(_directoryTable[DirectoryId], FileName);
}

public sealed class DuplicateGroup
{
    public int GroupId { get; }
    public long FileSize { get; }
    public string Sha256Hex { get; }
    public IReadOnlyList<DuplicateFileItem> Files { get; }
    public int DistinctPhysicalCount { get; }
    public bool HasHardLinks { get; }

    public string ShortSha256 => Sha256Hex.Length > 12 ? Sha256Hex[..12] : Sha256Hex;
    public string RepresentativeFileName => Files.Count > 0 ? Files[0].FileName : string.Empty;
    public long ReclaimableBytes => FileSize * Math.Max(0, DistinctPhysicalCount - 1);

    public DuplicateGroup(
        int groupId,
        long fileSize,
        string sha256Hex,
        IReadOnlyList<DuplicateFileItem> files,
        int distinctPhysicalCount,
        bool hasHardLinks)
    {
        GroupId = groupId;
        FileSize = fileSize;
        Sha256Hex = sha256Hex;
        Files = files;
        DistinctPhysicalCount = distinctPhysicalCount;
        HasHardLinks = hasHardLinks;
    }
}

public sealed record DuplicateDetectionResult(
    IReadOnlyList<DuplicateGroup> Groups,
    IReadOnlyList<string> DirectoryTable,
    long TotalDuplicateFiles,
    long TotalReclaimableBytes,
    long SkippedCloudPlaceholderCount,
    long ScannedFileCount,
    IReadOnlyList<ScanIssue> Issues,
    TimeSpan Elapsed,
    bool WasCancelled,
    bool AbortedByNetworkFailure);
