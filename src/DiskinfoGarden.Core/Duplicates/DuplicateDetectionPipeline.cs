using System.Collections.Concurrent;
using System.Diagnostics;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Localization;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Settings;

namespace DiskinfoGarden.Core.Duplicates;

public sealed class DuplicateDetectionOptions
{
    public const long BytesPerMiB = 1024L * 1024L;

    public long MinFileSizeBytes { get; init; } = 1024;
    public bool ExcludeHiddenAndSystem { get; init; } = true;
    public bool ExcludeCloudPlaceholders { get; init; } = true;
    public bool FullCheckUnlimited { get; init; } = false;
    public long FullCheckThresholdBytes { get; init; } = 100L * BytesPerMiB;
    public long QuickCheckSampleSizeBytes { get; init; } = 5L * BytesPerMiB;
    public bool DetectSuspectedCorruption { get; init; } = true;
    public IReadOnlyList<string> ExcludePatterns { get; init; } = [];
    public int MaxConsecutiveNetworkErrors { get; init; } = 20;
    public AppSettings? AppSettings { get; init; }

    public static DuplicateComparisonMode ResolveComparisonMode(
        long fileSizeBytes,
        bool fullCheckUnlimited,
        long fullCheckThresholdBytes,
        long quickCheckSampleSizeBytes)
    {
        if (fullCheckUnlimited)
        {
            return DuplicateComparisonMode.FullCheck;
        }

        if (fileSizeBytes <= fullCheckThresholdBytes)
        {
            return DuplicateComparisonMode.FullCheck;
        }

        // Prevent 64-bit overflow when computing 2 * S
        long sample = Math.Max(1L, quickCheckSampleSizeBytes);
        long doubleSample = sample > long.MaxValue / 2 ? long.MaxValue : sample * 2L;
        if (fileSizeBytes <= doubleSample)
        {
            return DuplicateComparisonMode.FullCheck;
        }

        return DuplicateComparisonMode.QuickCheck;
    }
}

public sealed class DuplicateDetectionPipeline
{
    private static readonly int[] NetworkRetryDelaysMs = [200, 600];

    private readonly StorageProfileDetector _profileDetector;
    private readonly FileSystemScanner _scanner;
    private readonly HashService _hashService;
    private readonly HardLinkChecker _hardLinkChecker;

    public DuplicateDetectionPipeline(
        StorageProfileDetector? profileDetector = null,
        FileSystemScanner? scanner = null,
        HashService? hashService = null,
        HardLinkChecker? hardLinkChecker = null)
    {
        _profileDetector = profileDetector ?? new StorageProfileDetector();
        _scanner = scanner ?? new FileSystemScanner();
        _hashService = hashService ?? new HashService();
        _hardLinkChecker = hardLinkChecker ?? new HardLinkChecker();
    }

    private sealed class AtomicCounter
    {
        private int _value;
        public int Increment() => Interlocked.Increment(ref _value);
        public void Reset() => Interlocked.Exchange(ref _value, 0);
    }

    private readonly record struct FileCandidate(
        int DirectoryId,
        string FileName,
        long Size,
        DateTime LastWriteTimeUtc,
        StorageProfile Profile);

    private readonly record struct QuickHeadCandidate(
        FileCandidate Candidate,
        string HeadHashHex);

    private readonly record struct QuickEvaluatedCandidate(
        FileCandidate Candidate,
        string HeadHashHex,
        string TailHashHex,
        bool IsTailAllZero);

    public async Task<DuplicateDetectionResult> DetectAsync(
        IEnumerable<string> targetPaths,
        DuplicateDetectionOptions? options = null,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new DuplicateDetectionOptions();
        // 0-byte files are always excluded per confirmed specification.
        long effectiveMinSize = Math.Max(1, options.MinFileSizeBytes);
        bool fullCheckUnlimited = options.FullCheckUnlimited;
        long fullCheckThreshold = Math.Max(0, options.FullCheckThresholdBytes);
        long quickSampleSize = Math.Max(1, options.QuickCheckSampleSizeBytes);
        bool detectCorruption = options.DetectSuspectedCorruption;

        var stopwatch = Stopwatch.StartNew();

        // Stage 0: Path normalization & containment deduplication
        var normalizedResult = PathNormalizer.DeduplicateAndPruneTargets(targetPaths);
        var issues = new ConcurrentQueue<ScanIssue>();

        var directoryTable = new List<string>(1024);
        var dirTableLock = new object();

        int RegisterDirectory(string dirPath)
        {
            lock (dirTableLock)
            {
                int id = directoryTable.Count;
                directoryTable.Add(dirPath);
                return id;
            }
        }

        string GetCandidateFullPath(FileCandidate c) => Path.Combine(directoryTable[c.DirectoryId], c.FileName);

        long scannedFiles = 0;
        long scannedDirs = 0;
        long scannedBytes = 0;
        long processedCandidates = 0;
        long totalCandidates = 0;
        string phase = LocalizationService.Instance.Get("Dup.Stage.Metadata");
        string currentPath = string.Empty;
        bool abortedByNetwork = false;

        using var progressTimer = progress is not null
            ? new Timer(_ =>
            {
                progress.Report(new ScanProgress(
                    Phase: Volatile.Read(ref phase),
                    ScannedFileCount: Interlocked.Read(ref scannedFiles),
                    ScannedDirectoryCount: Interlocked.Read(ref scannedDirs),
                    ScannedBytes: Interlocked.Read(ref scannedBytes),
                    CurrentPath: Volatile.Read(ref currentPath),
                    IssueCount: issues.Count,
                    Elapsed: stopwatch.Elapsed,
                    ProcessedCandidates: Interlocked.Read(ref processedCandidates),
                    TotalCandidates: Interlocked.Read(ref totalCandidates)));
            }, null, TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(150))
            : null;

        // Stage 1: Metadata collection & size grouping (zero file content reads)
        var sizeBuckets = new Dictionary<long, List<FileCandidate>>(4096);
        var sizeBucketsLock = new object();

        var scanOptions = new ScanOptions
        {
            ExcludePatterns = options.ExcludePatterns,
            ExcludeHiddenAndSystem = options.ExcludeHiddenAndSystem,
            ExcludeCloudPlaceholders = options.ExcludeCloudPlaceholders,
            MaxConsecutiveNetworkErrors = options.MaxConsecutiveNetworkErrors
        };

        using var throttlePool = new StorageThrottlePool();

        var targetTasks = new List<Task<bool>>();
        foreach (var rootPath in normalizedResult.EffectivePaths)
        {
            if (!Directory.Exists(LongPathHelper.ToSafeIoPath(rootPath)))
            {
                issues.Enqueue(new ScanIssue(DateTime.UtcNow, rootPath, ScanIssueKind.Vanished, "Target directory not found."));
                continue;
            }

            var profile = _profileDetector.DetectProfile(rootPath, options.AppSettings);
            int rootDirId = RegisterDirectory(rootPath);
            Interlocked.Increment(ref scannedDirs);

            targetTasks.Add(_scanner.ScanDirectoryTreeAsync(
                rootState: (DirId: rootDirId, Path: rootPath),
                getPath: static s => s.Path,
                storageProfile: profile,
                throttlePool: throttlePool,
                options: scanOptions,
                onDirectoryEnumerated: (state, entries) =>
                {
                    var childStates = new List<(int DirId, string Path)>();
                    var localCandidates = new List<FileCandidate>();
                    long localBytes = 0;
                    long localFileCount = 0;

                    for (int i = 0; i < entries.Count; i++)
                    {
                        var entry = entries[i];
                        if (entry.IsDirectory)
                        {
                            var childPath = Path.Combine(state.Path, entry.Name);
                            int childId = RegisterDirectory(childPath);
                            childStates.Add((childId, childPath));
                        }
                        else
                        {
                            localFileCount++;
                            localBytes += entry.Size;

                            if (entry.Size >= effectiveMinSize)
                            {
                                localCandidates.Add(new FileCandidate(
                                    state.DirId,
                                    entry.Name,
                                    entry.Size,
                                    entry.LastWriteTimeUtc,
                                    profile));
                            }
                        }
                    }

                    if (localCandidates.Count > 0)
                    {
                        lock (sizeBucketsLock)
                        {
                            for (int i = 0; i < localCandidates.Count; i++)
                            {
                                var cand = localCandidates[i];
                                if (!sizeBuckets.TryGetValue(cand.Size, out var bucket))
                                {
                                    bucket = new List<FileCandidate>(2);
                                    sizeBuckets[cand.Size] = bucket;
                                }
                                bucket.Add(cand);
                            }
                        }
                    }

                    if (childStates.Count > 0)
                    {
                        Interlocked.Add(ref scannedDirs, childStates.Count);
                    }

                    if (localFileCount > 0)
                    {
                        Interlocked.Add(ref scannedFiles, localFileCount);
                    }

                    if (localBytes > 0)
                    {
                        Interlocked.Add(ref scannedBytes, localBytes);
                    }

                    return childStates;
                },
                issues: issues,
                onDirectoryStarted: p => Volatile.Write(ref currentPath, p),
                cancellationToken: cancellationToken));
        }

        if (targetTasks.Count > 0)
        {
            var abortFlags = await Task.WhenAll(targetTasks).ConfigureAwait(false);
            abortedByNetwork = abortFlags.Any(f => f);
        }

        // Partition size buckets (count >= 2) into FullCheck vs QuickCheck
        var fullCheckSizeGroups = new List<List<FileCandidate>>();
        var quickCheckSizeGroups = new List<List<FileCandidate>>();
        foreach (var kv in sizeBuckets)
        {
            if (kv.Value.Count < 2)
            {
                continue;
            }

            var mode = DuplicateDetectionOptions.ResolveComparisonMode(
                kv.Key,
                fullCheckUnlimited,
                fullCheckThreshold,
                quickSampleSize);

            if (mode == DuplicateComparisonMode.FullCheck)
            {
                fullCheckSizeGroups.Add(kv.Value);
            }
            else
            {
                quickCheckSizeGroups.Add(kv.Value);
            }
        }
        sizeBuckets.Clear();
        sizeBuckets.TrimExcess();

        var groups = new List<DuplicateGroup>();
        int nextGroupId = 1;

        // =========================================================================
        // BRANCH A: FULL CHECK (early-reject 4KB head+tail XxHash128 -> full SHA-256)
        // =========================================================================
        if (!cancellationToken.IsCancellationRequested && !abortedByNetwork && fullCheckSizeGroups.Count > 0)
        {
            Volatile.Write(ref phase, LocalizationService.Instance.Get("Dup.Stage.PartialHash"));
            var fullStage2Candidates = fullCheckSizeGroups.SelectMany(static g => g).ToList();
            fullCheckSizeGroups.Clear();
            fullCheckSizeGroups.TrimExcess();

            Interlocked.Exchange(ref totalCandidates, fullStage2Candidates.Count);
            Interlocked.Exchange(ref processedCandidates, 0);

            var partialBuckets = new ConcurrentDictionary<(long Size, UInt128 PartialHash), ConcurrentBag<FileCandidate>>();
            using (var hashThrottle = new StorageThrottlePool())
            {
                var consecutiveNetErr = new AtomicCounter();
                using var stage2Cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var stage2Token = stage2Cts.Token;

                int maxDegree = Math.Max(1, fullStage2Candidates.Max(static c => c.Profile.HashConcurrency));
                await Parallel.ForEachAsync(
                    fullStage2Candidates,
                    new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = CancellationToken.None },
                    async (candidate, _) =>
                    {
                        if (stage2Token.IsCancellationRequested) return;

                        var fullPath = GetCandidateFullPath(candidate);
                        Volatile.Write(ref currentPath, fullPath);

                        var sem = hashThrottle.GetSemaphore(candidate.Profile.ResourceKey, candidate.Profile.HashConcurrency);
                        try { await sem.WaitAsync(stage2Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { return; }

                        try
                        {
                            var partialHash = await ExecuteWithNetworkRetryAsync(
                                () => _hashService.ComputePartialHashAsync(fullPath, candidate.Size, stage2Token),
                                fullPath,
                                candidate.Profile.IsNetwork,
                                issues,
                                options.MaxConsecutiveNetworkErrors,
                                consecutiveNetErr,
                                () => { abortedByNetwork = true; stage2Cts.Cancel(); },
                                stage2Token).ConfigureAwait(false);

                            if (partialHash.HasValue)
                            {
                                var bag = partialBuckets.GetOrAdd((candidate.Size, partialHash.Value), static _ => []);
                                bag.Add(candidate);
                            }
                        }
                        finally
                        {
                            sem.Release();
                            Interlocked.Increment(ref processedCandidates);
                        }
                    }).ConfigureAwait(false);
            }

            fullStage2Candidates.Clear();
            fullStage2Candidates.TrimExcess();

            var stage3Candidates = new List<FileCandidate>();
            foreach (var bag in partialBuckets.Values)
            {
                if (bag.Count >= 2)
                {
                    stage3Candidates.AddRange(bag);
                }
            }
            partialBuckets.Clear();

            if (!cancellationToken.IsCancellationRequested && !abortedByNetwork && stage3Candidates.Count > 0)
            {
                Volatile.Write(ref phase, LocalizationService.Instance.Get("Dup.Stage.FullHash"));
                Interlocked.Exchange(ref totalCandidates, stage3Candidates.Count);
                Interlocked.Exchange(ref processedCandidates, 0);

                var confirmedHashBuckets = new ConcurrentDictionary<(long Size, string Sha256), ConcurrentBag<FileCandidate>>();
                using (var hashThrottle = new StorageThrottlePool())
                {
                    var consecutiveNetErr = new AtomicCounter();
                    using var stage3Cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var stage3Token = stage3Cts.Token;

                    int maxDegree = Math.Max(1, stage3Candidates.Max(static c => c.Profile.HashConcurrency));
                    await Parallel.ForEachAsync(
                        stage3Candidates,
                        new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = CancellationToken.None },
                        async (candidate, _) =>
                        {
                            if (stage3Token.IsCancellationRequested) return;

                            var fullPath = GetCandidateFullPath(candidate);
                            Volatile.Write(ref currentPath, fullPath);

                            var sem = hashThrottle.GetSemaphore(candidate.Profile.ResourceKey, candidate.Profile.HashConcurrency);
                            try { await sem.WaitAsync(stage3Token).ConfigureAwait(false); }
                            catch (OperationCanceledException) { return; }

                            try
                            {
                                var sha = await ExecuteWithNetworkRetryRefAsync(
                                    () => _hashService.ComputeFullSha256VerifiedAsync(
                                        fullPath,
                                        candidate.Size,
                                        candidate.LastWriteTimeUtc,
                                        candidate.Profile.ReadBufferSizeBytes,
                                        stage3Token),
                                    fullPath,
                                    candidate.Profile.IsNetwork,
                                    issues,
                                    options.MaxConsecutiveNetworkErrors,
                                    consecutiveNetErr,
                                    () => { abortedByNetwork = true; stage3Cts.Cancel(); },
                                    stage3Token).ConfigureAwait(false);

                                if (sha is not null)
                                {
                                    var bag = confirmedHashBuckets.GetOrAdd((candidate.Size, sha), static _ => []);
                                    bag.Add(candidate);
                                }
                            }
                            finally
                            {
                                sem.Release();
                                Interlocked.Increment(ref processedCandidates);
                            }
                        }).ConfigureAwait(false);
                }

                stage3Candidates.Clear();
                stage3Candidates.TrimExcess();

                foreach (var kv in confirmedHashBuckets)
                {
                    if (kv.Value.Count < 2) continue;

                    var items = kv.Value
                        .Select(c =>
                        {
                            var item = new DuplicateFileItem(
                                directoryId: c.DirectoryId,
                                fileName: c.FileName,
                                size: c.Size,
                                lastWriteTimeUtc: c.LastWriteTimeUtc,
                                storageType: c.Profile.StorageType,
                                isNetwork: c.Profile.IsNetwork,
                                directoryTable: directoryTable)
                            {
                                MatchKind = DuplicateMatchKind.ExactMatch,
                                HeadHashHex = kv.Key.Sha256,
                                IsSuspectedCorrupt = false
                            };
                            return item;
                        })
                        .OrderBy(i => i.GetFullPath(), StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    var (distinctPhysicalCount, hasHardLinks) = _hardLinkChecker.AnalyzeGroup(items);
                    groups.Add(new DuplicateGroup(
                        groupId: nextGroupId++,
                        fileSize: kv.Key.Size,
                        sha256Hex: kv.Key.Sha256,
                        files: items,
                        distinctPhysicalCount: distinctPhysicalCount,
                        hasHardLinks: hasHardLinks,
                        comparisonMode: DuplicateComparisonMode.FullCheck));
                }

                confirmedHashBuckets.Clear();
            }
        }
        else
        {
            fullCheckSizeGroups.Clear();
        }

        // =========================================================================
        // BRANCH B: QUICK CHECK (Head S bytes -> discard singletons -> Tail S bytes + 0x00 check)
        // =========================================================================
        if (!cancellationToken.IsCancellationRequested && !abortedByNetwork && quickCheckSizeGroups.Count > 0)
        {
            Volatile.Write(ref phase, LocalizationService.Instance.Get("Dup.Stage.QuickHead"));
            var headCandidates = quickCheckSizeGroups.SelectMany(static g => g).ToList();
            quickCheckSizeGroups.Clear();
            quickCheckSizeGroups.TrimExcess();

            Interlocked.Exchange(ref totalCandidates, headCandidates.Count);
            Interlocked.Exchange(ref processedCandidates, 0);

            var headBuckets = new ConcurrentDictionary<(long Size, string HeadHash), ConcurrentBag<QuickHeadCandidate>>();
            using (var hashThrottle = new StorageThrottlePool())
            {
                var consecutiveNetErr = new AtomicCounter();
                using var headCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var headToken = headCts.Token;

                int maxDegree = Math.Max(1, headCandidates.Max(static c => c.Profile.HashConcurrency));
                await Parallel.ForEachAsync(
                    headCandidates,
                    new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = CancellationToken.None },
                    async (candidate, _) =>
                    {
                        if (headToken.IsCancellationRequested) return;

                        var fullPath = GetCandidateFullPath(candidate);
                        Volatile.Write(ref currentPath, fullPath);

                        var sem = hashThrottle.GetSemaphore(candidate.Profile.ResourceKey, candidate.Profile.HashConcurrency);
                        try { await sem.WaitAsync(headToken).ConfigureAwait(false); }
                        catch (OperationCanceledException) { return; }

                        try
                        {
                            var headHash = await ExecuteWithNetworkRetryRefAsync(
                                () => _hashService.ComputeHeadHashAsync(
                                    fullPath,
                                    candidate.Size,
                                    quickSampleSize,
                                    candidate.LastWriteTimeUtc,
                                    candidate.Profile.ReadBufferSizeBytes,
                                    headToken),
                                fullPath,
                                candidate.Profile.IsNetwork,
                                issues,
                                options.MaxConsecutiveNetworkErrors,
                                consecutiveNetErr,
                                () => { abortedByNetwork = true; headCts.Cancel(); },
                                headToken).ConfigureAwait(false);

                            if (headHash is not null)
                            {
                                var bag = headBuckets.GetOrAdd((candidate.Size, headHash), static _ => []);
                                bag.Add(new QuickHeadCandidate(candidate, headHash));
                            }
                        }
                        finally
                        {
                            sem.Release();
                            Interlocked.Increment(ref processedCandidates);
                        }
                    }).ConfigureAwait(false);
            }

            headCandidates.Clear();
            headCandidates.TrimExcess();

            // Only files with >=1 head-matching peer proceed to Tail S-byte check!
            var tailInputCandidates = new List<QuickHeadCandidate>();
            foreach (var bag in headBuckets.Values)
            {
                if (bag.Count >= 2)
                {
                    tailInputCandidates.AddRange(bag);
                }
            }
            headBuckets.Clear();

            if (!cancellationToken.IsCancellationRequested && !abortedByNetwork && tailInputCandidates.Count > 0)
            {
                Volatile.Write(ref phase, LocalizationService.Instance.Get("Dup.Stage.QuickTail"));
                Interlocked.Exchange(ref totalCandidates, tailInputCandidates.Count);
                Interlocked.Exchange(ref processedCandidates, 0);

                var evaluatedByHead = new ConcurrentDictionary<(long Size, string HeadHash), ConcurrentBag<QuickEvaluatedCandidate>>();
                using (var hashThrottle = new StorageThrottlePool())
                {
                    var consecutiveNetErr = new AtomicCounter();
                    using var tailCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var tailToken = tailCts.Token;

                    int maxDegree = Math.Max(1, tailInputCandidates.Max(static c => c.Candidate.Profile.HashConcurrency));
                    await Parallel.ForEachAsync(
                        tailInputCandidates,
                        new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = CancellationToken.None },
                        async (hc, _) =>
                        {
                            if (tailToken.IsCancellationRequested) return;

                            var candidate = hc.Candidate;
                            var fullPath = GetCandidateFullPath(candidate);
                            Volatile.Write(ref currentPath, fullPath);

                            var sem = hashThrottle.GetSemaphore(candidate.Profile.ResourceKey, candidate.Profile.HashConcurrency);
                            try { await sem.WaitAsync(tailToken).ConfigureAwait(false); }
                            catch (OperationCanceledException) { return; }

                            try
                            {
                                var tailResult = await ExecuteWithNetworkRetryTailAsync(
                                    () => _hashService.ComputeTailHashAndZeroCheckAsync(
                                        fullPath,
                                        candidate.Size,
                                        quickSampleSize,
                                        candidate.LastWriteTimeUtc,
                                        candidate.Profile.ReadBufferSizeBytes,
                                        tailToken),
                                    fullPath,
                                    candidate.Profile.IsNetwork,
                                    issues,
                                    options.MaxConsecutiveNetworkErrors,
                                    consecutiveNetErr,
                                    () => { abortedByNetwork = true; tailCts.Cancel(); },
                                    tailToken).ConfigureAwait(false);

                                if (tailResult.HasValue)
                                {
                                    var bag = evaluatedByHead.GetOrAdd((candidate.Size, hc.HeadHashHex), static _ => []);
                                    bag.Add(new QuickEvaluatedCandidate(
                                        candidate,
                                        hc.HeadHashHex,
                                        tailResult.Value.TailHashHex,
                                        tailResult.Value.IsAllZero));
                                }
                            }
                            finally
                            {
                                sem.Release();
                                Interlocked.Increment(ref processedCandidates);
                            }
                        }).ConfigureAwait(false);
                }

                tailInputCandidates.Clear();
                tailInputCandidates.TrimExcess();

                Volatile.Write(ref phase, LocalizationService.Instance.Get("Dup.Stage.HardLink"));
                foreach (var kv in evaluatedByHead)
                {
                    if (kv.Value.Count < 2) continue;

                    var items = kv.Value
                        .Select(ec => new DuplicateFileItem(
                            directoryId: ec.Candidate.DirectoryId,
                            fileName: ec.Candidate.FileName,
                            size: ec.Candidate.Size,
                            lastWriteTimeUtc: ec.Candidate.LastWriteTimeUtc,
                            storageType: ec.Candidate.Profile.StorageType,
                            isNetwork: ec.Candidate.Profile.IsNetwork,
                            directoryTable: directoryTable)
                        {
                            HeadHashHex = ec.HeadHashHex,
                            TailHashHex = ec.TailHashHex,
                            IsTailAllZero = ec.IsTailAllZero
                        })
                        .ToList();

                    DuplicateGroup.EvaluateQuickCheckItems(items, detectCorruption);
                    var (distinctPhysicalCount, hasHardLinks) = _hardLinkChecker.AnalyzeGroup(items);

                    groups.Add(new DuplicateGroup(
                        groupId: nextGroupId++,
                        fileSize: kv.Key.Size,
                        sha256Hex: kv.Key.HeadHash,
                        files: items,
                        distinctPhysicalCount: distinctPhysicalCount,
                        hasHardLinks: hasHardLinks,
                        comparisonMode: DuplicateComparisonMode.QuickCheck));
                }

                evaluatedByHead.Clear();
            }
        }
        else
        {
            quickCheckSizeGroups.Clear();
        }

        // Final sorting: ReclaimableBytes DESC -> Hash (grouped) -> Category (Exact/Probable/Candidate/Corrupt) -> FileSize DESC
        SortDuplicateGroups(groups);

        long totalDuplicateFiles = groups.Sum(static g => (long)g.Files.Count);
        long totalReclaimableBytes = groups.Sum(static g => g.ReclaimableBytes);

        var issueList = issues.ToArray();
        long skippedCloudCount = issueList.LongCount(static i => i.Kind == ScanIssueKind.CloudPlaceholder);

        stopwatch.Stop();

        progress?.Report(new ScanProgress(
            Phase: cancellationToken.IsCancellationRequested
                ? LocalizationService.Instance.Get("Main.Status.Cancelled")
                : abortedByNetwork
                    ? LocalizationService.Instance.Get("Main.Status.NetworkAborted")
                    : LocalizationService.Instance.Get("Main.Status.Completed"),
            ScannedFileCount: Interlocked.Read(ref scannedFiles),
            ScannedDirectoryCount: Interlocked.Read(ref scannedDirs),
            ScannedBytes: Interlocked.Read(ref scannedBytes),
            CurrentPath: string.Empty,
            IssueCount: issueList.Length,
            Elapsed: stopwatch.Elapsed,
            ProcessedCandidates: Interlocked.Read(ref totalCandidates),
            TotalCandidates: Interlocked.Read(ref totalCandidates)));

        return new DuplicateDetectionResult(
            Groups: groups,
            DirectoryTable: directoryTable,
            TotalDuplicateFiles: totalDuplicateFiles,
            TotalReclaimableBytes: totalReclaimableBytes,
            SkippedCloudPlaceholderCount: skippedCloudCount,
            ScannedFileCount: Interlocked.Read(ref scannedFiles),
            Issues: issueList,
            Elapsed: stopwatch.Elapsed,
            WasCancelled: cancellationToken.IsCancellationRequested,
            AbortedByNetworkFailure: abortedByNetwork);
    }

    /// <summary>
    /// Section 7.1: Performs on-demand Full Check (full SHA-256) on a single QuickCheck candidate group
    /// without re-scanning any other groups.
    /// - Re-verifies existence, size, and timestamp before hashing; modified files are reported as stale.
    /// - Returns only ExactMatch groups (count >= 2) with zero corruption warnings.
    /// - On cancellation, returns WasCancelled = true so the caller does not overwrite the UI list
    ///   (while still reporting any stale files detected prior to cancellation).
    /// </summary>
    public async Task<FullCheckGroupResult> RunFullCheckOnGroupAsync(
        DuplicateGroup candidateGroup,
        int startGroupId,
        AppSettings? appSettings = null,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var issues = new ConcurrentQueue<ScanIssue>();
        var stalePaths = new ConcurrentBag<string>();
        var hashedBuckets = new ConcurrentDictionary<string, ConcurrentBag<DuplicateFileItem>>(StringComparer.OrdinalIgnoreCase);

        long totalFiles = candidateGroup.Files.Count;
        long processed = 0;

        string phase = LocalizationService.Instance.Get("Dup.Stage.FullHash");
        string currentPath = string.Empty;

        using var progressTimer = progress is not null
            ? new Timer(_ =>
            {
                progress.Report(new ScanProgress(
                    Phase: phase,
                    ScannedFileCount: Interlocked.Read(ref processed),
                    ScannedDirectoryCount: 1,
                    ScannedBytes: Interlocked.Read(ref processed) * candidateGroup.FileSize,
                    CurrentPath: Volatile.Read(ref currentPath),
                    IssueCount: issues.Count,
                    Elapsed: stopwatch.Elapsed,
                    ProcessedCandidates: Interlocked.Read(ref processed),
                    TotalCandidates: totalFiles));
            }, null, TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(150))
            : null;

        using var hashThrottle = new StorageThrottlePool();
        var items = candidateGroup.Files.ToList();

        var profiles = items.ToDictionary(
            item => item,
            item => _profileDetector.DetectProfile(item.DirectoryPath, appSettings));

        int maxDegree = Math.Max(1, profiles.Values.Max(static p => p.HashConcurrency));

        await Parallel.ForEachAsync(
            items,
            new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = CancellationToken.None },
            async (item, _) =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                var fullPath = item.GetFullPath();
                Volatile.Write(ref currentPath, fullPath);
                var profile = profiles[item];
                var sem = hashThrottle.GetSemaphore(profile.ResourceKey, profile.HashConcurrency);

                try
                {
                    await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    var sha = await _hashService.ComputeFullSha256VerifiedAsync(
                        fullPath,
                        item.Size,
                        item.LastWriteTimeUtc,
                        profile.ReadBufferSizeBytes,
                        cancellationToken).ConfigureAwait(false);

                    var bag = hashedBuckets.GetOrAdd(sha, static _ => []);
                    bag.Add(item);
                }
                catch (OperationCanceledException)
                {
                    // Cancelled; do not mark stale or issue.
                }
                catch (FileChangedDuringScanException ex)
                {
                    item.IsStale = true;
                    stalePaths.Add(fullPath);
                    issues.Enqueue(new ScanIssue(DateTime.UtcNow, fullPath, ScanIssueKind.Other, ex.Message));
                }
                catch (FileNotFoundException ex)
                {
                    item.IsStale = true;
                    stalePaths.Add(fullPath);
                    issues.Enqueue(new ScanIssue(DateTime.UtcNow, fullPath, ScanIssueKind.Vanished, ex.Message));
                }
                catch (Exception ex)
                {
                    issues.Enqueue(FileSystemScanner.ClassifyException(fullPath, ex, profile.IsNetwork));
                }
                finally
                {
                    sem.Release();
                    Interlocked.Increment(ref processed);
                }
            }).ConfigureAwait(false);

        stopwatch.Stop();

        if (cancellationToken.IsCancellationRequested)
        {
            progress?.Report(new ScanProgress(
                LocalizationService.Instance.Get("Main.Status.Cancelled"),
                Interlocked.Read(ref processed),
                1,
                0,
                string.Empty,
                issues.Count,
                stopwatch.Elapsed,
                Interlocked.Read(ref processed),
                totalFiles));

            return new FullCheckGroupResult([], stalePaths.ToArray(), issues.ToArray(), WasCancelled: true);
        }

        var exactGroups = new List<DuplicateGroup>();
        int nextId = startGroupId;

        foreach (var kv in hashedBuckets)
        {
            if (kv.Value.Count < 2)
            {
                continue;
            }

            var groupFiles = kv.Value
                .Select(old => new DuplicateFileItem(
                    directoryId: old.DirectoryId,
                    fileName: old.FileName,
                    size: old.Size,
                    lastWriteTimeUtc: old.LastWriteTimeUtc,
                    storageType: old.StorageType,
                    isNetwork: old.IsNetwork,
                    directoryTable: old.DirectoryTable)
                {
                    MatchKind = DuplicateMatchKind.ExactMatch,
                    SubGroupLabel = null,
                    HeadHashHex = kv.Key,
                    TailHashHex = null,
                    IsTailAllZero = false,
                    IsSuspectedCorrupt = false,
                    ZipIntegrityStatus = old.ZipIntegrityStatus,
                    ZipIntegrityDetail = old.ZipIntegrityDetail
                })
                .OrderBy(i => i.GetFullPath(), StringComparer.OrdinalIgnoreCase)
                .ToList();

            var (distinctPhysicalCount, hasHardLinks) = _hardLinkChecker.AnalyzeGroup(groupFiles);
            exactGroups.Add(new DuplicateGroup(
                groupId: nextId++,
                fileSize: candidateGroup.FileSize,
                sha256Hex: kv.Key,
                files: groupFiles,
                distinctPhysicalCount: distinctPhysicalCount,
                hasHardLinks: hasHardLinks,
                comparisonMode: DuplicateComparisonMode.FullCheck));
        }

        SortDuplicateGroups(exactGroups);

        progress?.Report(new ScanProgress(
            LocalizationService.Instance.Get("Main.Status.Completed"),
            totalFiles,
            1,
            totalFiles * candidateGroup.FileSize,
            string.Empty,
            issues.Count,
            stopwatch.Elapsed,
            totalFiles,
            totalFiles));

        return new FullCheckGroupResult(exactGroups, stalePaths.ToArray(), issues.ToArray(), WasCancelled: false);
    }

    public static void SortDuplicateGroups(List<DuplicateGroup> groups)
    {
        groups.Sort(static (a, b) =>
        {
            int reclaimCmp = b.ReclaimableBytes.CompareTo(a.ReclaimableBytes);
            if (reclaimCmp != 0)
            {
                return reclaimCmp;
            }

            int catCmp = a.SortCategoryRank.CompareTo(b.SortCategoryRank);
            if (catCmp != 0)
            {
                return catCmp;
            }

            int hashCmp = StringComparer.OrdinalIgnoreCase.Compare(a.Sha256Hex, b.Sha256Hex);
            if (hashCmp != 0)
            {
                return hashCmp;
            }

            return b.FileSize.CompareTo(a.FileSize);
        });
    }

    private static async Task<UInt128?> ExecuteWithNetworkRetryAsync(
        Func<Task<UInt128>> operation,
        string path,
        bool isNetwork,
        ConcurrentQueue<ScanIssue> issues,
        int maxConsecutiveErrors,
        AtomicCounter consecutiveErrors,
        Action onAbort,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var result = await operation().ConfigureAwait(false);
                consecutiveErrors.Reset();
                return result;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (FileChangedDuringScanException ex)
            {
                issues.Enqueue(new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.Other, ex.Message));
                return null;
            }
            catch (IOException ex) when (FileSystemScanner.IsTransientNetworkException(ex, isNetwork))
            {
                if (attempt < NetworkRetryDelaysMs.Length)
                {
                    await Task.Delay(NetworkRetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
                    continue;
                }

                issues.Enqueue(new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.NetworkError, ex.Message));
                if (consecutiveErrors.Increment() >= maxConsecutiveErrors)
                {
                    onAbort();
                }
                return null;
            }
            catch (Exception ex)
            {
                issues.Enqueue(FileSystemScanner.ClassifyException(path, ex, isNetwork));
                return null;
            }
        }
    }

    private static async Task<string?> ExecuteWithNetworkRetryRefAsync(
        Func<Task<string>> operation,
        string path,
        bool isNetwork,
        ConcurrentQueue<ScanIssue> issues,
        int maxConsecutiveErrors,
        AtomicCounter consecutiveErrors,
        Action onAbort,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var result = await operation().ConfigureAwait(false);
                consecutiveErrors.Reset();
                return result;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (FileChangedDuringScanException ex)
            {
                issues.Enqueue(new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.Other, ex.Message));
                return null;
            }
            catch (IOException ex) when (FileSystemScanner.IsTransientNetworkException(ex, isNetwork))
            {
                if (attempt < NetworkRetryDelaysMs.Length)
                {
                    await Task.Delay(NetworkRetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
                    continue;
                }

                issues.Enqueue(new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.NetworkError, ex.Message));
                if (consecutiveErrors.Increment() >= maxConsecutiveErrors)
                {
                    onAbort();
                }
                return null;
            }
            catch (Exception ex)
            {
                issues.Enqueue(FileSystemScanner.ClassifyException(path, ex, isNetwork));
                return null;
            }
        }
    }

    private static async Task<TailHashResult?> ExecuteWithNetworkRetryTailAsync(
        Func<Task<TailHashResult>> operation,
        string path,
        bool isNetwork,
        ConcurrentQueue<ScanIssue> issues,
        int maxConsecutiveErrors,
        AtomicCounter consecutiveErrors,
        Action onAbort,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var result = await operation().ConfigureAwait(false);
                consecutiveErrors.Reset();
                return result;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (FileChangedDuringScanException ex)
            {
                issues.Enqueue(new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.Other, ex.Message));
                return null;
            }
            catch (IOException ex) when (FileSystemScanner.IsTransientNetworkException(ex, isNetwork))
            {
                if (attempt < NetworkRetryDelaysMs.Length)
                {
                    await Task.Delay(NetworkRetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
                    continue;
                }

                issues.Enqueue(new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.NetworkError, ex.Message));
                if (consecutiveErrors.Increment() >= maxConsecutiveErrors)
                {
                    onAbort();
                }
                return null;
            }
            catch (Exception ex)
            {
                issues.Enqueue(FileSystemScanner.ClassifyException(path, ex, isNetwork));
                return null;
            }
        }
    }
}
