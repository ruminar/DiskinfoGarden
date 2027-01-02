namespace DiskinfoGarden.Core.Models;

public readonly record struct FilePhysicalId(uint VolumeSerialNumber, ulong FileIndex);

public readonly record struct SegmentFingerprint(string HashHex, bool IsAllZero);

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
    public IReadOnlyList<SegmentFingerprint>? SegmentFingerprints { get; set; }
    public int MatchedSegmentCount { get; set; }
    public int TotalSegmentCount { get; set; }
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
    public int TotalSegmentCount { get; }
    public int MinMatchedSegmentCount { get; }
    public int MaxMatchedSegmentCount { get; }

    public string ShortSha256 => Sha256Hex.Length > 12 ? Sha256Hex[..12] : Sha256Hex;
    public string RepresentativeFileName => Files.Count > 0 ? Files[0].FileName : string.Empty;
    public bool IsQuickCheck => ComparisonMode == DuplicateComparisonMode.QuickCheck;

    /// <summary>
    /// Secondary sort priority: 0 = ExactMatch, 1 = ProbableMatch (with or without corrupt), 2 = SuspectedCorrupt only.
    /// </summary>
    public int SortCategoryRank =>
        ComparisonMode == DuplicateComparisonMode.FullCheck
            ? 0
            : HasProbableMatches
                ? 1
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
        HasProbableMatches = files.Any(static f => f.MatchKind == DuplicateMatchKind.ProbableMatch && !f.IsSuspectedCorrupt);
        PrimaryMatchKind = comparisonMode == DuplicateComparisonMode.FullCheck
            ? DuplicateMatchKind.ExactMatch
            : HasProbableMatches
                ? DuplicateMatchKind.ProbableMatch
                : DuplicateMatchKind.CandidateOnly;

        if (comparisonMode == DuplicateComparisonMode.QuickCheck && files.Count > 0)
        {
            TotalSegmentCount = files.Max(static f => f.TotalSegmentCount);
            if (TotalSegmentCount > 0)
            {
                MinMatchedSegmentCount = files.Min(static f => f.MatchedSegmentCount);
                MaxMatchedSegmentCount = files.Max(static f => f.MatchedSegmentCount);
            }
        }

        ReclaimableBytes = reclaimableBytesOverride ?? ComputeReclaimableBytes(fileSize, files, distinctPhysicalCount, comparisonMode);
    }

    /// <summary>
    /// Checks whether two QuickCheck items are compatible across all sampled segments:
    /// - Segment 0 (head) must match exactly.
    /// - Segments 1..N-1 must match exactly, OR (when allowZeroTolerance is true) at least one side must be all-zero.
    /// </summary>
    public static bool AreQuickCheckCompatible(
        DuplicateFileItem a,
        DuplicateFileItem b,
        bool allowZeroTolerance = true)
    {
        var sigA = a.SegmentFingerprints;
        var sigB = b.SegmentFingerprints;
        if (sigA is not null && sigB is not null)
        {
            return AreSignaturesCompatible(sigA, sigB, allowZeroTolerance);
        }

        // Legacy fallback when SegmentFingerprints are not populated
        if (!string.Equals(a.HeadHashHex, b.HeadHashHex, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.Equals(a.TailHashHex, b.TailHashHex, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return allowZeroTolerance && (a.IsTailAllZero || b.IsTailAllZero);
    }

    public static bool AreSignaturesCompatible(
        IReadOnlyList<SegmentFingerprint> sigA,
        IReadOnlyList<SegmentFingerprint> sigB,
        bool allowZeroTolerance = true)
    {
        if (sigA.Count == 0 || sigA.Count != sigB.Count)
        {
            return false;
        }

        // Segment 0 (head) must always match exactly (no cross-head bridging).
        if (!string.Equals(sigA[0].HashHex, sigB[0].HashHex, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (int i = 1; i < sigA.Count; i++)
        {
            if (string.Equals(sigA[i].HashHex, sigB[i].HashHex, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (allowZeroTolerance && (sigA[i].IsAllZero || sigB[i].IsAllZero))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    public static int CountMatchingSegments(
        IReadOnlyList<SegmentFingerprint> sigA,
        IReadOnlyList<SegmentFingerprint> sigB)
    {
        int n = Math.Min(sigA.Count, sigB.Count);
        int matched = 0;
        for (int i = 0; i < n; i++)
        {
            if (string.Equals(sigA[i].HashHex, sigB[i].HashHex, StringComparison.OrdinalIgnoreCase))
            {
                matched++;
            }
        }
        return matched;
    }

    /// <summary>
    /// Calculates reclaimable bytes:
    /// - FullCheck: FileSize * max(0, DistinctPhysicalCount - 1)
    /// - QuickCheck (reference value):
    ///   * For each healthy ProbableMatch subgroup, keep 1 distinct physical entity and count (distinct - 1).
    ///   * For each suspected-corrupt item, count its physical entity ONLY IF at least one healthy
    ///     (!IsSuspectedCorrupt), QuickCheck-compatible, physically distinct retention candidate exists in the group.
    ///   * Never double-count the same physical entity (hard-link safe).
    ///   * If both sides are suspected corrupt with no healthy keeper, reclaimable is 0 B.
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

        var reclaimablePhysicalKeys = new HashSet<string>(StringComparer.Ordinal);

        // 1. Healthy ProbableMatch subgroups: keep 1 physical entity per exact subgroup
        var subgroupPhysicalKeys = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var item in files)
        {
            if (item.IsSuspectedCorrupt || item.MatchKind != DuplicateMatchKind.ProbableMatch)
            {
                continue;
            }

            string subKey = !string.IsNullOrEmpty(item.SubGroupLabel)
                ? $"sub:{item.SubGroupLabel}"
                : BuildSignatureKey(item);
            if (!subgroupPhysicalKeys.TryGetValue(subKey, out var list))
            {
                list = [];
                subgroupPhysicalKeys[subKey] = list;
            }

            string physKey = GetPhysicalIdentityKey(item);
            if (!list.Contains(physKey, StringComparer.Ordinal))
            {
                list.Add(physKey);
            }
        }

        foreach (var physList in subgroupPhysicalKeys.Values)
        {
            // Preserve physList[0], mark physList[1..] as reclaimable
            for (int i = 1; i < physList.Count; i++)
            {
                reclaimablePhysicalKeys.Add(physList[i]);
            }
        }

        // 2. Suspected-corrupt files: count ONLY when a healthy, compatible, physically distinct keeper exists
        var healthyFiles = files.Where(static f => !f.IsSuspectedCorrupt).ToList();
        if (healthyFiles.Count > 0)
        {
            foreach (var corrupt in files)
            {
                if (!corrupt.IsSuspectedCorrupt)
                {
                    continue;
                }

                string corruptPhys = GetPhysicalIdentityKey(corrupt);
                bool hasHealthyCompatibleKeeper = false;
                for (int i = 0; i < healthyFiles.Count; i++)
                {
                    var keeper = healthyFiles[i];
                    if (string.Equals(GetPhysicalIdentityKey(keeper), corruptPhys, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (AreQuickCheckCompatible(corrupt, keeper, allowZeroTolerance: true))
                    {
                        hasHealthyCompatibleKeeper = true;
                        break;
                    }
                }

                if (hasHealthyCompatibleKeeper)
                {
                    reclaimablePhysicalKeys.Add(corruptPhys);
                }
            }
        }

        return fileSize * reclaimablePhysicalKeys.Count;
    }

    private static string GetPhysicalIdentityKey(DuplicateFileItem item) =>
        item.PhysicalId.HasValue
            ? $"phys:{item.PhysicalId.Value.VolumeSerialNumber}:{item.PhysicalId.Value.FileIndex}"
            : $"path:{item.GetFullPath().ToUpperInvariant()}";

    private static string BuildSignatureKey(DuplicateFileItem item)
    {
        if (item.SegmentFingerprints is { Count: > 0 } segs)
        {
            return string.Join('|', segs.Select(static s => s.IsAllZero ? $"0:{s.HashHex}" : $"1:{s.HashHex}"));
        }
        return $"{item.HeadHashHex ?? string.Empty}|{item.TailHashHex ?? string.Empty}|{(item.IsTailAllZero ? '0' : '1')}";
    }

    private sealed class EquivalenceClass
    {
        public int Id { get; init; }
        public string SignatureKey { get; init; } = string.Empty;
        public IReadOnlyList<SegmentFingerprint> Fingerprints { get; init; } = [];
        public List<DuplicateFileItem> Items { get; } = [];
        public HashSet<int> CompatiblePeerIds { get; } = [];
    }

    /// <summary>
    /// Evaluates QuickCheck items using exact equivalence classes + compatibility graph (zero I/O).
    /// - Splits surviving files into connected components of compatible classes (each component >= 2 files).
    /// - Guarantees non-matching files never merge into the same ProbableMatch subgroup via a corrupt bridge.
    /// - Flags IsSuspectedCorrupt on any class that has an all-zero segment opposed by a compatible peer's non-zero segment.
    /// - Computes MatchedSegmentCount / TotalSegmentCount for every item.
    /// </summary>
    public static List<List<DuplicateFileItem>> EvaluateQuickCheckComponents(
        IReadOnlyList<DuplicateFileItem> items,
        bool detectSuspectedCorruption)
    {
        if (items.Count < 2)
        {
            return [];
        }

        // 1. Group into exact N-segment equivalence classes
        var classMap = new Dictionary<string, EquivalenceClass>(StringComparer.OrdinalIgnoreCase);
        var classes = new List<EquivalenceClass>();

        foreach (var item in items)
        {
            var sigKey = BuildSignatureKey(item);
            if (!classMap.TryGetValue(sigKey, out var eq))
            {
                eq = new EquivalenceClass
                {
                    Id = classes.Count,
                    SignatureKey = sigKey,
                    Fingerprints = item.SegmentFingerprints ?? []
                };
                classMap[sigKey] = eq;
                classes.Add(eq);
            }
            eq.Items.Add(item);
        }

        // 2. Build compatibility edges between distinct equivalence classes
        if (detectSuspectedCorruption)
        {
            for (int i = 0; i < classes.Count; i++)
            {
                for (int j = i + 1; j < classes.Count; j++)
                {
                    if (AreQuickCheckCompatible(classes[i].Items[0], classes[j].Items[0], allowZeroTolerance: true))
                    {
                        classes[i].CompatiblePeerIds.Add(j);
                        classes[j].CompatiblePeerIds.Add(i);
                    }
                }
            }
        }

        // 3. Extract connected components of surviving classes (|Items| >= 2 OR CompatiblePeerIds.Count > 0)
        var visited = new bool[classes.Count];
        var resultComponents = new List<List<DuplicateFileItem>>();

        for (int i = 0; i < classes.Count; i++)
        {
            if (visited[i])
            {
                continue;
            }

            bool alive = classes[i].Items.Count >= 2 || classes[i].CompatiblePeerIds.Count > 0;
            if (!alive)
            {
                visited[i] = true;
                continue;
            }

            var compClasses = new List<EquivalenceClass>();
            var queue = new Queue<int>();
            visited[i] = true;
            queue.Enqueue(i);

            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                compClasses.Add(classes[cur]);
                foreach (int nb in classes[cur].CompatiblePeerIds)
                {
                    if (!visited[nb])
                    {
                        visited[nb] = true;
                        queue.Enqueue(nb);
                    }
                }
            }

            var compItems = EvaluateSingleComponent(compClasses, detectSuspectedCorruption);
            if (compItems.Count >= 2)
            {
                resultComponents.Add(compItems);
            }
        }

        return resultComponents;
    }

    private static List<DuplicateFileItem> EvaluateSingleComponent(
        List<EquivalenceClass> compClasses,
        bool detectSuspectedCorruption)
    {
        var classById = compClasses.ToDictionary(static c => c.Id);
        var isCorruptByClass = new Dictionary<int, bool>(compClasses.Count);
        var matchedByClass = new Dictionary<int, int>(compClasses.Count);
        int totalSegments = compClasses.Max(static c => c.Fingerprints.Count);

        // Determine IsSuspectedCorrupt for each equivalence class in this component:
        // True iff some segment k is all-zero in this class while at least one compatible peer has non-zero at segment k.
        foreach (var eq in compClasses)
        {
            bool isCorrupt = false;
            if (detectSuspectedCorruption && eq.Fingerprints.Count > 0 && eq.CompatiblePeerIds.Count > 0)
            {
                for (int k = 1; k < eq.Fingerprints.Count && !isCorrupt; k++)
                {
                    if (!eq.Fingerprints[k].IsAllZero)
                    {
                        continue;
                    }

                    foreach (int peerId in eq.CompatiblePeerIds)
                    {
                        var peer = classById[peerId];
                        if (k < peer.Fingerprints.Count && !peer.Fingerprints[k].IsAllZero)
                        {
                            isCorrupt = true;
                            break;
                        }
                    }
                }
            }

            isCorruptByClass[eq.Id] = isCorrupt;
        }

        // Compute MatchedSegmentCount for each class
        foreach (var eq in compClasses)
        {
            bool isCorrupt = isCorruptByClass[eq.Id];
            int n = eq.Fingerprints.Count;

            if (!isCorrupt && eq.Items.Count >= 2)
            {
                matchedByClass[eq.Id] = n;
            }
            else if (n > 0 && eq.CompatiblePeerIds.Count > 0)
            {
                // Prefer measuring matched segments against healthy compatible peers if available
                var healthyPeers = eq.CompatiblePeerIds.Where(pid => !isCorruptByClass[pid]).ToList();
                var comparePeers = healthyPeers.Count > 0 ? healthyPeers : eq.CompatiblePeerIds.ToList();

                int bestMatched = 0;
                foreach (int pid in comparePeers)
                {
                    int m = CountMatchingSegments(eq.Fingerprints, classById[pid].Fingerprints);
                    if (m > bestMatched)
                    {
                        bestMatched = m;
                    }
                }
                matchedByClass[eq.Id] = bestMatched;
            }
            else
            {
                matchedByClass[eq.Id] = n;
            }
        }

        // Order classes deterministically so ProbableMatch subgroups get stable A, B, C... labels
        var orderedClasses = compClasses
            .OrderBy(c => isCorruptByClass[c.Id] ? 1 : 0)
            .ThenByDescending(static c => c.Items.Count)
            .ThenBy(static c => c.SignatureKey, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int subGroupIndex = 0;
        var allItems = new List<DuplicateFileItem>();

        foreach (var eq in orderedClasses)
        {
            bool isCorrupt = isCorruptByClass[eq.Id];
            bool isProbable = !isCorrupt && eq.Items.Count >= 2;
            string? label = isProbable ? FormatSubGroupLabel(subGroupIndex++) : null;
            int matched = matchedByClass[eq.Id];

            foreach (var item in eq.Items)
            {
                item.MatchKind = isProbable ? DuplicateMatchKind.ProbableMatch : DuplicateMatchKind.CandidateOnly;
                item.SubGroupLabel = label;
                item.IsSuspectedCorrupt = isCorrupt;
                item.MatchedSegmentCount = matched;
                item.TotalSegmentCount = totalSegments;
                allItems.Add(item);
            }
        }

        // Order items within the group: healthy ProbableMatch (A, B...), healthy keeper CandidateOnly, then SuspectedCorrupt
        allItems.Sort(static (a, b) =>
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

            int segCmp = b.MatchedSegmentCount.CompareTo(a.MatchedSegmentCount);
            if (segCmp != 0)
            {
                return segCmp;
            }

            return StringComparer.OrdinalIgnoreCase.Compare(a.GetFullPath(), b.GetFullPath());
        });

        return allItems;
    }

    private static int GetItemDisplayRank(DuplicateFileItem item)
    {
        if (item.IsSuspectedCorrupt)
        {
            return 3;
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
    /// Re-evaluates a group after files have been removed (deleted), with zero extra disk I/O.
    /// Returns 0, 1, or multiple surviving groups (e.g., if removing a corrupt bridge splits two independent subgroups).
    /// </summary>
    public static IReadOnlyList<DuplicateGroup> ReevaluateAfterRemoval(
        DuplicateGroup original,
        IReadOnlySet<string> removedFullPaths,
        bool detectSuspectedCorruption,
        ref int nextGroupId)
    {
        var remaining = original.Files
            .Where(f => !removedFullPaths.Contains(f.GetFullPath()))
            .ToList();

        if (remaining.Count < 2)
        {
            return [];
        }

        if (original.ComparisonMode == DuplicateComparisonMode.FullCheck)
        {
            return [BuildGroupFromRemaining(original.GroupId, original.FileSize, original.Sha256Hex, remaining, DuplicateComparisonMode.FullCheck)];
        }

        var components = EvaluateQuickCheckComponents(remaining, detectSuspectedCorruption);
        if (components.Count == 0)
        {
            return [];
        }

        var result = new List<DuplicateGroup>(components.Count);
        for (int i = 0; i < components.Count; i++)
        {
            int gid = i == 0 ? original.GroupId : nextGroupId++;
            result.Add(BuildGroupFromRemaining(gid, original.FileSize, original.Sha256Hex, components[i], DuplicateComparisonMode.QuickCheck));
        }
        return result;
    }

    private static DuplicateGroup BuildGroupFromRemaining(
        int groupId,
        long fileSize,
        string sha256Hex,
        List<DuplicateFileItem> items,
        DuplicateComparisonMode mode)
    {
        var physCounts = new Dictionary<FilePhysicalId, List<DuplicateFileItem>>();
        int unidentified = 0;
        foreach (var item in items)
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
            groupId: groupId,
            fileSize: fileSize,
            sha256Hex: sha256Hex,
            files: items,
            distinctPhysicalCount: distinctPhysical,
            hasHardLinks: hasHardLinks,
            comparisonMode: mode);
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
