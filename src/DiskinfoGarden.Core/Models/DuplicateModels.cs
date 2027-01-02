namespace DiskinfoGarden.Core.Models;

public readonly record struct FilePhysicalId(uint VolumeSerialNumber, ulong FileIndex);

public enum DuplicateComparisonMode
{
    FullCheck = 0,
    QuickCheck = 1
}

public enum DuplicateMatchKind
{
    ExactMatch = 0,
    ProbableMatch = 1,
    CandidateOnly = 2
}

public enum ZipIntegrityStatus
{
    NotChecked = 0,
    Valid = 1,
    Corrupted = 2,
    CannotInspect = 3,
    Cancelled = 4
}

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

    public DuplicateMatchKind MatchKind { get; set; } = DuplicateMatchKind.ExactMatch;
    public string? SubGroupLabel { get; set; }
    public string? HeadHashHex { get; set; }
    public string? TailHashHex { get; set; }
    public bool IsTailAllZero { get; set; }
    public bool IsSuspectedCorrupt { get; set; }
    public bool IsStale { get; set; }
    public ZipIntegrityStatus ZipIntegrityStatus { get; set; } = ZipIntegrityStatus.NotChecked;
    public string? ZipIntegrityDetail { get; set; }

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

    public IReadOnlyList<string> DirectoryTable => _directoryTable;
}

public sealed class DuplicateGroup
{
    public int GroupId { get; }
    public long FileSize { get; }
    public DuplicateComparisonMode ComparisonMode { get; }
    public string Sha256Hex { get; }
    public IReadOnlyList<DuplicateFileItem> Files { get; }
    public int DistinctPhysicalCount { get; }
    public bool HasHardLinks { get; }
    public long ReclaimableBytes { get; }
    public bool HasSuspectedCorruption { get; }
    public bool HasProbableMatches { get; }
    public DuplicateMatchKind PrimaryMatchKind { get; }

    public string ShortSha256 => Sha256Hex.Length > 12 ? Sha256Hex[..12] : Sha256Hex;
    public string RepresentativeFileName => Files.Count > 0 ? Files[0].FileName : string.Empty;
    public bool IsQuickCheck => ComparisonMode == DuplicateComparisonMode.QuickCheck;

    /// <summary>
    /// Secondary sort priority: 0 = ExactMatch, 1 = ProbableMatch, 2 = CandidateOnly (no corrupt), 3 = CandidateOnly with suspected corruption.
    /// </summary>
    public int SortCategoryRank =>
        ComparisonMode == DuplicateComparisonMode.FullCheck
            ? 0
            : HasProbableMatches
                ? 1
                : HasSuspectedCorruption
                    ? 3
                    : 2;

    public DuplicateGroup(
        int groupId,
        long fileSize,
        string sha256Hex,
        IReadOnlyList<DuplicateFileItem> files,
        int distinctPhysicalCount,
        bool hasHardLinks,
        DuplicateComparisonMode comparisonMode = DuplicateComparisonMode.FullCheck,
        long? reclaimableBytesOverride = null)
    {
        GroupId = groupId;
        FileSize = fileSize;
        Sha256Hex = sha256Hex;
        Files = files;
        DistinctPhysicalCount = distinctPhysicalCount;
        HasHardLinks = hasHardLinks;
        ComparisonMode = comparisonMode;
        HasSuspectedCorruption = files.Any(static f => f.IsSuspectedCorrupt);
        HasProbableMatches = files.Any(static f => f.MatchKind == DuplicateMatchKind.ProbableMatch);
        PrimaryMatchKind = comparisonMode == DuplicateComparisonMode.FullCheck
            ? DuplicateMatchKind.ExactMatch
            : HasProbableMatches
                ? DuplicateMatchKind.ProbableMatch
                : DuplicateMatchKind.CandidateOnly;
        ReclaimableBytes = reclaimableBytesOverride ?? ComputeReclaimableBytes(fileSize, files, distinctPhysicalCount, comparisonMode);
    }

    /// <summary>
    /// Calculates reclaimable bytes:
    /// - FullCheck: FileSize * max(0, DistinctPhysicalCount - 1)
    /// - QuickCheck (reference value):
    ///   * Every distinct physical entity marked IsSuspectedCorrupt counts as reclaimable.
    ///   * For each non-corrupt ProbableMatch subgroup, keep 1 physical entity and count (distinct - 1) as reclaimable.
    ///   * Non-corrupt CandidateOnly items are kept (0 reclaimable).
    /// </summary>
    public static long ComputeReclaimableBytes(
        long fileSize,
        IReadOnlyList<DuplicateFileItem> files,
        int distinctPhysicalCount,
        DuplicateComparisonMode comparisonMode)
    {
        if (fileSize <= 0 || files.Count == 0)
        {
            return 0;
        }

        if (comparisonMode == DuplicateComparisonMode.FullCheck)
        {
            return fileSize * Math.Max(0, distinctPhysicalCount - 1);
        }

        long reclaimableCopies = 0;

        // 1. Suspected-corrupt files: count every distinct physical entity as reclaimable
        var corruptPhysicalKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in files)
        {
            if (!item.IsSuspectedCorrupt)
            {
                continue;
            }
            corruptPhysicalKeys.Add(GetPhysicalIdentityKey(item));
        }
        reclaimableCopies += corruptPhysicalKeys.Count;

        // 2. Non-corrupt ProbableMatch subgroups: keep 1 physical entity per subgroup
        var subgroupPhysicalSets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var item in files)
        {
            if (item.IsSuspectedCorrupt || item.MatchKind != DuplicateMatchKind.ProbableMatch)
            {
                continue;
            }

            string subKey = item.TailHashHex ?? item.SubGroupLabel ?? string.Empty;
            if (!subgroupPhysicalSets.TryGetValue(subKey, out var physSet))
            {
                physSet = new HashSet<string>(StringComparer.Ordinal);
                subgroupPhysicalSets[subKey] = physSet;
            }
            physSet.Add(GetPhysicalIdentityKey(item));
        }

        foreach (var physSet in subgroupPhysicalSets.Values)
        {
            if (physSet.Count > 1)
            {
                reclaimableCopies += physSet.Count - 1;
            }
        }

        return fileSize * reclaimableCopies;
    }

    private static string GetPhysicalIdentityKey(DuplicateFileItem item) =>
        item.PhysicalId.HasValue
            ? $"phys:{item.PhysicalId.Value.VolumeSerialNumber}:{item.PhysicalId.Value.FileIndex}"
            : $"path:{item.GetFullPath().ToUpperInvariant()}";

    /// <summary>
    /// Evaluates QuickCheck subgroups, MatchKind, and IsSuspectedCorrupt flags in-place for a list of same-size, same-head files.
    /// Zero I/O: uses already-computed TailHashHex and IsTailAllZero on each item.
    /// </summary>
    public static void EvaluateQuickCheckItems(List<DuplicateFileItem> items, bool detectSuspectedCorruption)
    {
        bool hasAnyNonZeroTail = items.Any(static f => !f.IsTailAllZero);
        var tailGroups = items
            .GroupBy(static f => f.TailHashHex ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static g => g.Count())
            .ThenBy(static g => g.Any(static f => f.IsTailAllZero) ? 1 : 0)
            .ThenBy(static g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int subGroupIndex = 0;
        foreach (var tg in tailGroups)
        {
            bool isProbable = tg.Count() >= 2;
            string? label = isProbable ? FormatSubGroupLabel(subGroupIndex++) : null;

            foreach (var item in tg)
            {
                item.MatchKind = isProbable ? DuplicateMatchKind.ProbableMatch : DuplicateMatchKind.CandidateOnly;
                item.SubGroupLabel = label;
                item.IsSuspectedCorrupt = detectSuspectedCorruption && item.IsTailAllZero && hasAnyNonZeroTail;
            }
        }

        // Order within candidate group: non-corrupt ProbableMatch (A, B...), non-corrupt CandidateOnly, then SuspectedCorrupt
        items.Sort(static (a, b) =>
        {
            int rankA = GetItemDisplayRank(a);
            int rankB = GetItemDisplayRank(b);
            if (rankA != rankB)
            {
                return rankA.CompareTo(rankB);
            }

            int subCmp = StringComparer.Ordinal.Compare(a.SubGroupLabel, b.SubGroupLabel);
            if (subCmp != 0)
            {
                return subCmp;
            }

            return StringComparer.OrdinalIgnoreCase.Compare(a.GetFullPath(), b.GetFullPath());
        });
    }

    private static int GetItemDisplayRank(DuplicateFileItem item)
    {
        if (item.IsSuspectedCorrupt)
        {
            return item.MatchKind == DuplicateMatchKind.ProbableMatch ? 3 : 4;
        }

        return item.MatchKind switch
        {
            DuplicateMatchKind.ExactMatch => 0,
            DuplicateMatchKind.ProbableMatch => 1,
            _ => 2
        };
    }

    private static string FormatSubGroupLabel(int index)
    {
        // A, B, ..., Z, AA, AB...
        string result = string.Empty;
        int n = index;
        do
        {
            result = (char)('A' + (n % 26)) + result;
            n = (n / 26) - 1;
        } while (n >= 0);
        return result;
    }

    /// <summary>
    /// Re-evaluates a group after files have been removed (deleted), without performing extra disk I/O.
    /// Returns null if fewer than 2 files remain.
    /// </summary>
    public static DuplicateGroup? ReevaluateAfterRemoval(
        DuplicateGroup original,
        IReadOnlySet<string> removedFullPaths,
        bool detectSuspectedCorruption)
    {
        var remaining = original.Files
            .Where(f => !removedFullPaths.Contains(f.GetFullPath()))
            .ToList();

        if (remaining.Count < 2)
        {
            return null;
        }

        if (original.ComparisonMode == DuplicateComparisonMode.QuickCheck)
        {
            EvaluateQuickCheckItems(remaining, detectSuspectedCorruption);
        }

        // Recompute distinct physical count & hard-link flags from stored PhysicalId
        var physCounts = new Dictionary<FilePhysicalId, List<DuplicateFileItem>>();
        int unidentified = 0;
        foreach (var item in remaining)
        {
            item.HardLinkGroupId = 0;
            item.IsHardLinkMember = false;
            if (item.PhysicalId.HasValue)
            {
                if (!physCounts.TryGetValue(item.PhysicalId.Value, out var list))
                {
                    list = [];
                    physCounts[item.PhysicalId.Value] = list;
                }
                list.Add(item);
            }
            else
            {
                unidentified++;
            }
        }

        bool hasHardLinks = false;
        int hlId = 1;
        foreach (var kv in physCounts)
        {
            if (kv.Value.Count > 1)
            {
                hasHardLinks = true;
                int id = hlId++;
                foreach (var m in kv.Value)
                {
                    m.HardLinkGroupId = id;
                    m.IsHardLinkMember = true;
                }
            }
        }

        int distinctPhysical = physCounts.Count + unidentified;
        return new DuplicateGroup(
            groupId: original.GroupId,
            fileSize: original.FileSize,
            sha256Hex: original.Sha256Hex,
            files: remaining,
            distinctPhysicalCount: distinctPhysical,
            hasHardLinks: hasHardLinks,
            comparisonMode: original.ComparisonMode);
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
    bool AbortedByNetworkFailure)
{
    public bool HasQuickCheckGroups => Groups.Any(static g => g.IsQuickCheck);
}

public sealed record FullCheckGroupResult(
    IReadOnlyList<DuplicateGroup> ExactGroups,
    IReadOnlyList<string> StaleFilePaths,
    IReadOnlyList<ScanIssue> Issues,
    bool WasCancelled);
