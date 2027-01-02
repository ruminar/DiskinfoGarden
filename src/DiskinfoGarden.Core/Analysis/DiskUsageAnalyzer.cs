using System.Collections.Concurrent;
using System.Diagnostics;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Localization;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Settings;

namespace DiskinfoGarden.Core.Analysis;

public sealed class DiskAnalysisOptions
{
    public IReadOnlyList<string> ExcludePatterns { get; init; } = [];
    public bool ExcludeHiddenAndSystem { get; init; } = false;
    public int MaxCachedFileEntries { get; init; } = 500_000;
    public int MaxConsecutiveNetworkErrors { get; init; } = 20;
    public AppSettings? AppSettings { get; init; }
}

public sealed class DiskUsageAnalyzer
{
    private readonly StorageProfileDetector _profileDetector;
    private readonly FileSystemScanner _scanner;

    public DiskUsageAnalyzer(
        StorageProfileDetector? profileDetector = null,
        FileSystemScanner? scanner = null)
    {
        _profileDetector = profileDetector ?? new StorageProfileDetector();
        _scanner = scanner ?? new FileSystemScanner();
    }

    public async Task<DiskAnalysisResult> AnalyzeAsync(
        string targetPath,
        DiskAnalysisOptions? options = null,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new DiskAnalysisOptions();
        var stopwatch = Stopwatch.StartNew();

        var normalized = LongPathHelper.NormalizeDirectoryPath(targetPath);
        if (!Directory.Exists(LongPathHelper.ToSafeIoPath(normalized)))
        {
            throw new DirectoryNotFoundException($"Target directory does not exist: {normalized}");
        }

        var driveSummary = _profileDetector.GetDriveSummary(normalized);
        var storageProfile = _profileDetector.DetectProfile(normalized, options.AppSettings);
        bool isDriveRoot = LongPathHelper.IsDriveRoot(normalized);

        DateTime rootLastWrite = default;
        try
        {
            rootLastWrite = Directory.GetLastWriteTimeUtc(LongPathHelper.ToSafeIoPath(normalized));
        }
        catch
        {
            // Ignore metadata failure on root.
        }

        var rootNode = new DirectoryNode(normalized, parent: null, lastWriteTimeUtc: rootLastWrite);
        var issues = new ConcurrentQueue<ScanIssue>();

        long scannedFiles = 0;
        long scannedDirs = 1;
        long scannedBytes = 0;
        long cachedFileEntries = 0;
        string currentPath = normalized;

        using var progressTimer = progress is not null
            ? new Timer(_ =>
            {
                progress.Report(new ScanProgress(
                    Phase: LocalizationService.Instance.Get("Main.Status.Analyzing"),
                    ScannedFileCount: Interlocked.Read(ref scannedFiles),
                    ScannedDirectoryCount: Interlocked.Read(ref scannedDirs),
                    ScannedBytes: Interlocked.Read(ref scannedBytes),
                    CurrentPath: Volatile.Read(ref currentPath),
                    IssueCount: issues.Count,
                    Elapsed: stopwatch.Elapsed));
            }, null, TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(150))
            : null;

        var scanOptions = new ScanOptions
        {
            ExcludePatterns = options.ExcludePatterns,
            ExcludeHiddenAndSystem = options.ExcludeHiddenAndSystem,
            ExcludeCloudPlaceholders = false,
            MaxConsecutiveNetworkErrors = options.MaxConsecutiveNetworkErrors
        };

        bool abortedByNetwork;
        using (var throttlePool = new StorageThrottlePool())
        {
            abortedByNetwork = await _scanner.ScanDirectoryTreeAsync(
                rootState: rootNode,
                getPath: static node => node.GetFullPath(),
                storageProfile: storageProfile,
                throttlePool: throttlePool,
                options: scanOptions,
                onDirectoryEnumerated: (node, entries) =>
                {
                    long directSize = 0;
                    long directFilesCount = 0;
                    var childDirs = new List<DirectoryNode>();
                    List<FileEntry>? fileList = null;

                    bool keepFiles = Interlocked.Read(ref cachedFileEntries) < options.MaxCachedFileEntries;
                    if (keepFiles)
                    {
                        fileList = new List<FileEntry>();
                    }
                    else
                    {
                        node.FilesEvicted = true;
                    }

                    for (int i = 0; i < entries.Count; i++)
                    {
                        var entry = entries[i];
                        if (entry.IsDirectory)
                        {
                            var childNode = new DirectoryNode(entry.Name, node, entry.LastWriteTimeUtc);
                            childDirs.Add(childNode);
                        }
                        else
                        {
                            directSize += entry.Size;
                            directFilesCount++;
                            if (fileList is not null)
                            {
                                fileList.Add(new FileEntry(entry.Name, entry.Size, entry.LastWriteTimeUtc, entry.Attributes));
                            }
                        }
                    }

                    node.DirectSize = directSize;
                    node.DirectFileCount = directFilesCount;
                    if (fileList is not null)
                    {
                        fileList.Sort(static (a, b) => b.Size.CompareTo(a.Size));
                        node.DirectFiles = fileList;
                        Interlocked.Add(ref cachedFileEntries, fileList.Count);
                    }

                    if (childDirs.Count > 0)
                    {
                        node.Subdirectories.AddRange(childDirs);
                        Interlocked.Add(ref scannedDirs, childDirs.Count);
                    }

                    if (directFilesCount > 0)
                    {
                        Interlocked.Add(ref scannedFiles, directFilesCount);
                    }

                    if (directSize > 0)
                    {
                        Interlocked.Add(ref scannedBytes, directSize);
                    }

                    return childDirs;
                },
                issues: issues,
                onDirectoryStarted: path => Volatile.Write(ref currentPath, path),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        // Bottom-up non-recursive aggregation & sorting
        AggregateAndSortTree(rootNode);

        stopwatch.Stop();

        var issueList = issues.ToArray();
        progress?.Report(new ScanProgress(
            Phase: cancellationToken.IsCancellationRequested
                ? LocalizationService.Instance.Get("Main.Status.Cancelled")
                : abortedByNetwork
                    ? LocalizationService.Instance.Get("Main.Status.NetworkAborted")
                    : LocalizationService.Instance.Get("Main.Status.Completed"),
            ScannedFileCount: rootNode.TotalFileCount,
            ScannedDirectoryCount: Interlocked.Read(ref scannedDirs),
            ScannedBytes: rootNode.TotalSize,
            CurrentPath: normalized,
            IssueCount: issueList.Length,
            Elapsed: stopwatch.Elapsed));

        return new DiskAnalysisResult(
            DriveSummary: driveSummary,
            RootNode: rootNode,
            ScannedBytes: rootNode.TotalSize,
            ScannedFileCount: rootNode.TotalFileCount,
            ScannedDirectoryCount: Interlocked.Read(ref scannedDirs),
            Issues: issueList,
            Elapsed: stopwatch.Elapsed,
            WasCancelled: cancellationToken.IsCancellationRequested,
            AbortedByNetworkFailure: abortedByNetwork,
            IsDriveRootScan: isDriveRoot,
            ScannedAtUtc: DateTime.UtcNow);
    }

    public static IReadOnlyList<FileEntry> LoadDirectFilesOnDemand(
        DirectoryNode node,
        IReadOnlyList<string>? excludePatterns = null,
        bool excludeHiddenAndSystem = false)
    {
        if (node.DirectFiles is not null && !node.FilesEvicted)
        {
            return node.DirectFiles;
        }

        var raw = FileSystemScanner.EnumerateDirectoryImmediate(node.GetFullPath(), out _);
        var files = new List<FileEntry>();
        foreach (var entry in raw)
        {
            if (entry.IsDirectory)
            {
                continue;
            }

            if (LongPathHelper.IsExcludedByPatterns(entry.Name.AsSpan(), excludePatterns))
            {
                continue;
            }

            if (excludeHiddenAndSystem && LongPathHelper.IsHiddenOrSystem(entry.Attributes))
            {
                continue;
            }

            files.Add(new FileEntry(entry.Name, entry.Size, entry.LastWriteTimeUtc, entry.Attributes));
        }

        files.Sort(static (a, b) => b.Size.CompareTo(a.Size));
        return files;
    }

    private static void AggregateAndSortTree(DirectoryNode root)
    {
        var postOrder = new Stack<DirectoryNode>();
        var visit = new Stack<DirectoryNode>();
        visit.Push(root);

        while (visit.Count > 0)
        {
            var current = visit.Pop();
            postOrder.Push(current);
            for (int i = 0; i < current.Subdirectories.Count; i++)
            {
                visit.Push(current.Subdirectories[i]);
            }
        }

        while (postOrder.Count > 0)
        {
            var node = postOrder.Pop();
            long totalSize = node.DirectSize;
            long totalFiles = node.DirectFileCount;
            long subDirCount = node.Subdirectories.Count;

            for (int i = 0; i < node.Subdirectories.Count; i++)
            {
                var child = node.Subdirectories[i];
                totalSize += child.TotalSize;
                totalFiles += child.TotalFileCount;
                subDirCount += child.SubdirectoryCount;
            }

            node.TotalSize = totalSize;
            node.TotalFileCount = totalFiles;
            node.SubdirectoryCount = subDirCount;

            if (node.Subdirectories.Count > 1)
            {
                node.Subdirectories.Sort(static (a, b) => b.TotalSize.CompareTo(a.TotalSize));
            }
        }
    }
}
