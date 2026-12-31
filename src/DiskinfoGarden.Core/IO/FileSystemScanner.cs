using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Threading.Channels;
using DiskinfoGarden.Core.Models;

namespace DiskinfoGarden.Core.IO;

public readonly record struct ScannedFsEntry(
    string Name,
    bool IsDirectory,
    long Size,
    DateTime LastWriteTimeUtc,
    FileAttributes Attributes);

public sealed class ScanOptions
{
    public IReadOnlyList<string> ExcludePatterns { get; init; } = [];
    public bool ExcludeHiddenAndSystem { get; init; } = false;
    public bool ExcludeCloudPlaceholders { get; init; } = false;
    public int MaxConsecutiveNetworkErrors { get; init; } = 20;
}

public sealed class FileSystemScanner
{
    private static readonly int[] NetworkRetryDelaysMs = [200, 600];

    public const int HResultSharingViolation = unchecked((int)0x80070020);
    public const int HResultLockViolation = unchecked((int)0x80070021);
    public const int HResultNetworkNameDeleted = unchecked((int)0x80070040);
    public const int HResultBadNetpath = unchecked((int)0x80070035);
    public const int HResultNetnameNotFound = unchecked((int)0x80070043);
    public const int HResultUnexpectedNetErr = unchecked((int)0x8007003B);
    public const int HResultSemTimeout = unchecked((int)0x80070079);

    public static bool IsLockException(IOException ex) =>
        ex.HResult is HResultSharingViolation or HResultLockViolation;

    public static bool IsTransientNetworkException(IOException ex, bool isNetworkPath)
    {
        if (ex.HResult is HResultNetworkNameDeleted or HResultBadNetpath or HResultNetnameNotFound or HResultUnexpectedNetErr or HResultSemTimeout)
        {
            return true;
        }

        return isNetworkPath && !IsLockException(ex);
    }

    public static List<ScannedFsEntry> EnumerateDirectoryImmediate(
        string directoryPath,
        out ScanIssue? errorIssue)
    {
        errorIssue = null;
        var results = new List<ScannedFsEntry>();
        try
        {
            var ioPath = LongPathHelper.ToSafeIoPath(directoryPath);
            var enumerable = CreateEnumerable(ioPath);
            foreach (var entry in enumerable)
            {
                results.Add(entry);
            }
        }
        catch (Exception ex)
        {
            errorIssue = ClassifyException(directoryPath, ex, LongPathHelper.IsNetworkPath(directoryPath));
        }

        return results;
    }

    public async Task<bool> ScanDirectoryTreeAsync<TState>(
        TState rootState,
        Func<TState, string> getPath,
        StorageProfile storageProfile,
        StorageThrottlePool throttlePool,
        ScanOptions options,
        Func<TState, IReadOnlyList<ScannedFsEntry>, IEnumerable<TState>> onDirectoryEnumerated,
        ConcurrentQueue<ScanIssue> issues,
        Action<string>? onDirectoryStarted,
        CancellationToken cancellationToken)
    {
        int workerCount = Math.Max(1, storageProfile.EnumerationConcurrency);
        var channel = Channel.CreateUnbounded<TState>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false
        });

        int pendingCount = 1;
        int consecutiveNetworkErrors = 0;
        int abortedByNetwork = 0;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = linkedCts.Token;

        if (token.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            await channel.Writer.WriteAsync(rootState, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        var semaphore = throttlePool.GetSemaphore(storageProfile.ResourceKey, workerCount);
        var workers = new Task[workerCount];

        for (int i = 0; i < workerCount; i++)
        {
            workers[i] = Task.Run(async () =>
            {
                try
                {
                    await foreach (var item in channel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                    {
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            var dirPath = getPath(item);
                            onDirectoryStarted?.Invoke(dirPath);

                            List<ScannedFsEntry>? entries = null;
                            await semaphore.WaitAsync(token).ConfigureAwait(false);
                            try
                            {
                                entries = await EnumerateWithRetryAsync(
                                    dirPath,
                                    storageProfile.IsNetwork,
                                    issues,
                                    () =>
                                    {
                                        int errCount = Interlocked.Increment(ref consecutiveNetworkErrors);
                                        if (errCount >= options.MaxConsecutiveNetworkErrors)
                                        {
                                            if (Interlocked.Exchange(ref abortedByNetwork, 1) == 0)
                                            {
                                                linkedCts.Cancel();
                                            }
                                        }
                                    },
                                    () => Interlocked.Exchange(ref consecutiveNetworkErrors, 0),
                                    token).ConfigureAwait(false);
                            }
                            finally
                            {
                                semaphore.Release();
                            }

                            if (entries is not null && !token.IsCancellationRequested)
                            {
                                var filtered = FilterAndRecordSpecialEntries(
                                    dirPath,
                                    entries,
                                    options,
                                    issues);

                                var childStates = onDirectoryEnumerated(item, filtered);
                                foreach (var child in childStates)
                                {
                                    Interlocked.Increment(ref pendingCount);
                                    if (!channel.Writer.TryWrite(child))
                                    {
                                        Interlocked.Decrement(ref pendingCount);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref pendingCount) == 0)
                            {
                                channel.Writer.TryComplete();
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    channel.Writer.TryComplete();
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return Volatile.Read(ref abortedByNetwork) == 1;
    }

    private static List<ScannedFsEntry> FilterAndRecordSpecialEntries(
        string parentDirPath,
        List<ScannedFsEntry> rawEntries,
        ScanOptions options,
        ConcurrentQueue<ScanIssue> issues)
    {
        var result = new List<ScannedFsEntry>(rawEntries.Count);

        for (int i = 0; i < rawEntries.Count; i++)
        {
            var entry = rawEntries[i];

            if (LongPathHelper.IsExcludedByPatterns(entry.Name.AsSpan(), options.ExcludePatterns))
            {
                continue;
            }

            if (options.ExcludeHiddenAndSystem && LongPathHelper.IsHiddenOrSystem(entry.Attributes))
            {
                continue;
            }

            if (LongPathHelper.IsReparsePoint(entry.Attributes))
            {
                issues.Enqueue(new ScanIssue(
                    DateTime.UtcNow,
                    Path.Combine(parentDirPath, entry.Name),
                    ScanIssueKind.ReparsePoint,
                    entry.IsDirectory
                        ? "Skipped reparse point directory (symlink/junction)."
                        : "Skipped reparse point file."));
                continue;
            }

            if (!entry.IsDirectory && options.ExcludeCloudPlaceholders && LongPathHelper.IsCloudPlaceholder(entry.Attributes))
            {
                issues.Enqueue(new ScanIssue(
                    DateTime.UtcNow,
                    Path.Combine(parentDirPath, entry.Name),
                    ScanIssueKind.CloudPlaceholder,
                    "Skipped cloud placeholder (not downloaded locally)."));
                continue;
            }

            result.Add(entry);
        }

        return result;
    }

    private static async Task<List<ScannedFsEntry>?> EnumerateWithRetryAsync(
        string dirPath,
        bool isNetwork,
        ConcurrentQueue<ScanIssue> issues,
        Action onNetworkError,
        Action onSuccess,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var ioPath = LongPathHelper.ToSafeIoPath(dirPath);
                var list = new List<ScannedFsEntry>(32);
                foreach (var entry in CreateEnumerable(ioPath))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return null;
                    }

                    list.Add(entry);
                }

                onSuccess();
                return list;
            }
            catch (PathTooLongException) when (!dirPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                try
                {
                    var extPath = LongPathHelper.ToExtendedLengthPath(dirPath);
                    var list = new List<ScannedFsEntry>(32);
                    foreach (var entry in CreateEnumerable(extPath))
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            return null;
                        }

                        list.Add(entry);
                    }

                    onSuccess();
                    return list;
                }
                catch (Exception retryEx)
                {
                    issues.Enqueue(ClassifyException(dirPath, retryEx, isNetwork));
                    return null;
                }
            }
            catch (IOException ex) when (IsTransientNetworkException(ex, isNetwork))
            {
                if (attempt < NetworkRetryDelaysMs.Length)
                {
                    await Task.Delay(NetworkRetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
                    continue;
                }

                issues.Enqueue(new ScanIssue(DateTime.UtcNow, dirPath, ScanIssueKind.NetworkError, ex.Message));
                onNetworkError();
                return null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                issues.Enqueue(ClassifyException(dirPath, ex, isNetwork));
                return null;
            }
        }
    }

    private static FileSystemEnumerable<ScannedFsEntry> CreateEnumerable(string directoryPath)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.None
        };

        return new FileSystemEnumerable<ScannedFsEntry>(
            directoryPath,
            static (ref FileSystemEntry entry) => new ScannedFsEntry(
                Name: entry.FileName.ToString(),
                IsDirectory: entry.IsDirectory,
                Size: entry.IsDirectory ? 0 : entry.Length,
                LastWriteTimeUtc: entry.LastWriteTimeUtc.UtcDateTime,
                Attributes: entry.Attributes),
            options);
    }

    public static ScanIssue ClassifyException(string path, Exception ex, bool isNetwork)
    {
        return ex switch
        {
            UnauthorizedAccessException => new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.AccessDenied, ex.Message),
            FileNotFoundException or DirectoryNotFoundException => new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.Vanished, ex.Message),
            PathTooLongException => new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.PathTooLong, ex.Message),
            IOException ioEx when IsLockException(ioEx) => new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.Locked, ioEx.Message),
            IOException ioEx when IsTransientNetworkException(ioEx, isNetwork) => new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.NetworkError, ioEx.Message),
            _ => new ScanIssue(DateTime.UtcNow, path, ScanIssueKind.Other, ex.Message)
        };
    }
}
