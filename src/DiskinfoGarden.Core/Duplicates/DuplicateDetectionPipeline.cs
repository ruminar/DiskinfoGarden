using System.Collections.Concurrent;
using System.Diagnostics;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Localization;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Settings;

namespace DiskinfoGarden.Core.Duplicates;

public sealed class DuplicateDetectionOptions
{
    public long MinFileSizeBytes { get; init; } = 1024;
    public bool ExcludeHiddenAndSystem { get; init; } = true;
    public bool ExcludeCloudPlaceholders { get; init; } = true;
    public IReadOnlyList<string> ExcludePatterns { get; init; } = [];
    public int MaxConsecutiveNetworkErrors { get; init; } = 20;
    public AppSettings? AppSettings { get; init; }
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

    public async Task<DuplicateDetectionResult> DetectAsync(
        IEnumerable<string> targetPaths,
        DuplicateDetectionOptions? options = null,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new DuplicateDetectionOptions();
        long effectiveMinSize = Math.Max(1, options.MinFileSizeBytes); // 0-byte files are always excluded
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

        // Discard unique size buckets immediately (progressive memory release)
        var sizeCandidateGroups = new List<List<FileCandidate>>();
        foreach (var bucket in sizeBuckets.Values)
        {
            if (bucket.Count >= 2)
            {
                sizeCandidateGroups.Add(bucket);
            }
        }
        sizeBuckets.Clear();
        sizeBuckets.TrimExcess();

        // Stage 2: Partial hash filtering (Head 4KB + Tail 4KB with XxHash128)
        List<List<FileCandidate>> partialCandidateGroups = [];
        if (!cancellationToken.IsCancellationRequested && !abortedByNetwork && sizeCandidateGroups.Count > 0)
        {
            Volatile.Write(ref phase, LocalizationService.Instance.Get("Dup.Stage.PartialHash"));
            long stage2Total = sizeCandidateGroups.Sum(static g => (long)g.Count);
            Interlocked.Exchange(ref totalCandidates, stage2Total);
            Interlocked.Exchange(ref processedCandidates, 0);

            var stage2Candidates = sizeCandidateGroups.SelectMany(static g => g).ToList();
            sizeCandidateGroups.Clear();
            sizeCandidateGroups.TrimExcess();

            var partialBuckets = new ConcurrentDictionary<(long Size, UInt128 PartialHash), ConcurrentBag<FileCandidate>>();
            using var hashThrottle = new StorageThrottlePool();
            var consecutiveNetErr = new AtomicCounter();

            using var stage2Cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stage2Token = stage2Cts.Token;

            var maxDegree = Math.Max(1, stage2Candidates.Max(static c => c.Profile.HashConcurrency));
            await Parallel.ForEachAsync(
                stage2Candidates,
                new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = CancellationToken.None },
                async (candidate, _) =>
                {
                    if (stage2Token.IsCancellationRequested)
                    {
                        return;
                    }

                    var fullPath = GetCandidateFullPath(candidate);
                    Volatile.Write(ref currentPath, fullPath);

                    var sem = hashThrottle.GetSemaphore(candidate.Profile.ResourceKey, candidate.Profile.HashConcurrency);
                    try
                    {
                        await sem.WaitAsync(stage2Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        var partialHash = await ExecuteWithNetworkRetryAsync(
                            () => _hashService.ComputePartialHashAsync(fullPath, candidate.Size, stage2Token),
                            fullPath,
                            candidate.Profile.IsNetwork,
                            issues,
                            options.MaxConsecutiveNetworkErrors,
                            consecutiveNetErr,
                            () =>
                            {
                                abortedByNetwork = true;
                                stage2Cts.Cancel();
                            },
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

            stage2Candidates.Clear();
            stage2Candidates.TrimExcess();

            foreach (var bag in partialBuckets.Values)
            {
                if (bag.Count >= 2)
                {
                    partialCandidateGroups.Add([.. bag]);
                }
            }
            partialBuckets.Clear();
        }
        else
        {
            sizeCandidateGroups.Clear();
        }

        // Stage 3: Full SHA-256 hash verification
        var confirmedHashBuckets = new ConcurrentDictionary<(long Size, string Sha256), ConcurrentBag<FileCandidate>>();
        if (!cancellationToken.IsCancellationRequested && !abortedByNetwork && partialCandidateGroups.Count > 0)
        {
            Volatile.Write(ref phase, LocalizationService.Instance.Get("Dup.Stage.FullHash"));
            long stage3Total = partialCandidateGroups.Sum(static g => (long)g.Count);
            Interlocked.Exchange(ref totalCandidates, stage3Total);
            Interlocked.Exchange(ref processedCandidates, 0);

            var stage3Candidates = partialCandidateGroups.SelectMany(static g => g).ToList();
            partialCandidateGroups.Clear();
            partialCandidateGroups.TrimExcess();

            using var hashThrottle = new StorageThrottlePool();
            var consecutiveNetErr = new AtomicCounter();

            using var stage3Cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stage3Token = stage3Cts.Token;

            var maxDegree = Math.Max(1, stage3Candidates.Max(static c => c.Profile.HashConcurrency));
            await Parallel.ForEachAsync(
                stage3Candidates,
                new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = CancellationToken.None },
                async (candidate, _) =>
                {
                    if (stage3Token.IsCancellationRequested)
                    {
                        return;
                    }

                    var fullPath = GetCandidateFullPath(candidate);
                    Volatile.Write(ref currentPath, fullPath);

                    var sem = hashThrottle.GetSemaphore(candidate.Profile.ResourceKey, candidate.Profile.HashConcurrency);
                    try
                    {
                        await sem.WaitAsync(stage3Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        var sha = await ExecuteWithNetworkRetryRefAsync(
                            () => _hashService.ComputeFullSha256Async(fullPath, candidate.Profile.ReadBufferSizeBytes, stage3Token),
                            fullPath,
                            candidate.Profile.IsNetwork,
                            issues,
                            options.MaxConsecutiveNetworkErrors,
                            consecutiveNetErr,
                            () =>
                            {
                                abortedByNetwork = true;
                                stage3Cts.Cancel();
                            },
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

            stage3Candidates.Clear();
            stage3Candidates.TrimExcess();
        }
        else
        {
            partialCandidateGroups.Clear();
        }

        // Stage 4: Hard-link analysis and final result assembly
        Volatile.Write(ref phase, LocalizationService.Instance.Get("Dup.Stage.HardLink"));
        var groups = new List<DuplicateGroup>();
        int groupId = 1;

        foreach (var kv in confirmedHashBuckets)
        {
            if (kv.Value.Count < 2)
            {
                continue;
            }

            var items = kv.Value
                .Select(c => new DuplicateFileItem(
                    directoryId: c.DirectoryId,
                    fileName: c.FileName,
                    size: c.Size,
                    lastWriteTimeUtc: c.LastWriteTimeUtc,
                    storageType: c.Profile.StorageType,
                    isNetwork: c.Profile.IsNetwork,
                    directoryTable: directoryTable))
                .OrderBy(i => i.GetFullPath(), StringComparer.OrdinalIgnoreCase)
                .ToList();

            var (distinctPhysicalCount, hasHardLinks) = _hardLinkChecker.AnalyzeGroup(items);

            groups.Add(new DuplicateGroup(
                groupId: groupId++,
                fileSize: kv.Key.Size,
                sha256Hex: kv.Key.Sha256,
                files: items,
                distinctPhysicalCount: distinctPhysicalCount,
                hasHardLinks: hasHardLinks));
        }

        confirmedHashBuckets.Clear();

        groups.Sort(static (a, b) =>
        {
            int reclaimCmp = b.ReclaimableBytes.CompareTo(a.ReclaimableBytes);
            if (reclaimCmp != 0)
            {
                return reclaimCmp;
            }
            return b.FileSize.CompareTo(a.FileSize);
        });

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
