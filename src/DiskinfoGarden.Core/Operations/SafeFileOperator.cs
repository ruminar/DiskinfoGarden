using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskinfoGarden.Core.Duplicates;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Models;

namespace DiskinfoGarden.Core.Operations;

public enum RecycleItemStatus
{
    Recycled,
    PermanentlyDeleted,
    RejectedNetworkPath,
    RejectedLastCopyGuard,
    RecycleBinUnavailable,
    SkippedVanished,
    SkippedModifiedToctou,
    Failed
}

public sealed record RecycleFileRequest(
    string FullPath,
    long? ExpectedSize = null,
    DateTime? ExpectedLastWriteTimeUtc = null,
    int? DuplicateGroupId = null,
    bool IsDirectory = false,
    FilePhysicalId? ExpectedPhysicalId = null,
    bool AllowPermanentDelete = false);

public sealed record RecycleItemResult(
    string FullPath,
    RecycleItemStatus Status,
    string Message);

public sealed record RecycleBatchResult(
    IReadOnlyList<RecycleItemResult> Items)
{
    public int RecycledCount => Items.Count(static i => i.Status is RecycleItemStatus.Recycled or RecycleItemStatus.PermanentlyDeleted);
    public int SkippedOrFailedCount => Items.Count - RecycledCount;
}

public sealed record DeletionSafetyReport(
    int FullGroupDeletionGroupCount,
    int UnverifiedRetentionFileCount,
    IReadOnlyList<string> PermanentDeleteRequiredPaths,
    IReadOnlyList<string> LocalRecyclePaths)
{
    public bool HasAnyWarning =>
        FullGroupDeletionGroupCount > 0 ||
        UnverifiedRetentionFileCount > 0 ||
        PermanentDeleteRequiredPaths.Count > 0;
}

public interface IRecycleBinProvider
{
    /// <summary>
    /// Moves a local file or directory strictly to the Windows Recycle Bin.
    /// Must fail rather than permanently deleting if the Recycle Bin cannot accept the item.
    /// </summary>
    void MoveToRecycleBin(string localPath);
}

public interface IPermanentDeleteProvider
{
    /// <summary>
    /// Permanently deletes a file or directory. Only invoked when the user has explicitly confirmed permanent deletion.
    /// </summary>
    void DeletePermanently(string path, bool isDirectory);
}

public sealed class Win32PermanentDeleteProvider : IPermanentDeleteProvider
{
    public void DeletePermanently(string path, bool isDirectory)
    {
        var ioPath = LongPathHelper.ToSafeIoPath(path);
        if (isDirectory)
        {
            Directory.Delete(ioPath, recursive: true);
        }
        else
        {
            var attrs = File.GetAttributes(ioPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(ioPath, attrs & ~FileAttributes.ReadOnly);
            }
            File.Delete(ioPath);
        }
    }
}

public sealed class Win32RecycleBinProvider : IRecycleBinProvider
{
    public void MoveToRecycleBin(string localPath)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            ExecuteOnStaThread(localPath);
            return;
        }

        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                ExecuteOnStaThread(localPath);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            throw captured;
        }
    }

    private static void ExecuteOnStaThread(string localPath)
    {
        var type = Type.GetTypeFromCLSID(Win32Native.CLSID_FileOperation)
            ?? throw new InvalidOperationException("Failed to resolve CLSID_FileOperation.");
        var fileOp = (Win32Native.IFileOperation)(Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Failed to instantiate IFileOperation."));

        try
        {
            // FOFX_RECYCLEONDELETE + FOF_ALLOWUNDO ensures strict Recycle Bin only;
            // if the item cannot be recycled (e.g., too large or Recycle Bin disabled),
            // Windows fails the operation instead of silently permanently deleting.
            uint flags =
                Win32Native.FOF_ALLOWUNDO |
                Win32Native.FOF_NOCONFIRMATION |
                Win32Native.FOF_SILENT |
                Win32Native.FOF_NOERRORUI |
                Win32Native.FOF_WANTNUKEWARNING |
                Win32Native.FOFX_RECYCLEONDELETE |
                Win32Native.FOFX_EARLYFAILURE;

            fileOp.SetOperationFlags(flags);

            var cleanPath = LongPathHelper.StripExtendedPrefix(localPath);
            int hr = Win32Native.SHCreateItemFromParsingName(
                cleanPath,
                IntPtr.Zero,
                in Win32Native.IID_IShellItem,
                out var shellItem);

            if (hr != 0 || shellItem is null)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            try
            {
                fileOp.DeleteItem(shellItem!, IntPtr.Zero);
                fileOp.PerformOperations();

                if (fileOp.GetAnyOperationsAborted())
                {
                    throw new IOException("Recycle Bin operation was aborted by Windows (item may be too large or Recycle Bin is disabled).");
                }
            }
            finally
            {
                if (shellItem is not null)
                {
                    Marshal.ReleaseComObject(shellItem);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(fileOp);
        }
    }
}

public sealed class SafeFileOperator
{
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".msi", ".msp", ".scr", ".pif", ".hta", ".lnk", ".reg",
        ".jar", ".msc", ".cpl", ".inf"
    };

    private readonly IRecycleBinProvider _recycleBinProvider;
    private readonly IPermanentDeleteProvider _permanentDeleteProvider;

    public SafeFileOperator(
        IRecycleBinProvider? recycleBinProvider = null,
        IPermanentDeleteProvider? permanentDeleteProvider = null)
    {
        _recycleBinProvider = recycleBinProvider ?? new Win32RecycleBinProvider();
        _permanentDeleteProvider = permanentDeleteProvider ?? new Win32PermanentDeleteProvider();
    }

    public static bool IsExecutableOrScriptFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && ExecutableExtensions.Contains(ext);
    }

    /// <summary>
    /// Checks whether at least one physically distinct copy remains unselected in a duplicate group.
    /// </summary>
    public static bool CanSafelySelectForRemoval(
        DuplicateGroup group,
        IReadOnlySet<DuplicateFileItem> selectedForRemoval)
    {
        if (group.Files.Count == 0)
        {
            return false;
        }

        int remainingCount = 0;
        var remainingPhysicalIds = new HashSet<FilePhysicalId>();
        int remainingUnidentified = 0;

        for (int i = 0; i < group.Files.Count; i++)
        {
            var item = group.Files[i];
            if (selectedForRemoval.Contains(item))
            {
                continue;
            }

            remainingCount++;
            if (item.PhysicalId.HasValue)
            {
                remainingPhysicalIds.Add(item.PhysicalId.Value);
            }
            else
            {
                remainingUnidentified++;
            }
        }

        return remainingCount >= 1 && (remainingPhysicalIds.Count + remainingUnidentified) >= 1;
    }

    /// <summary>
    /// Analyzes duplicate deletion selections to surface explicit warnings:
    /// - Entire group selected (no copy left)
    /// - Selected files without a confirmed ExactMatch copy remaining (e.g., QuickCheck group or all copies selected)
    /// - Network/UNC files requiring explicit permanent deletion
    /// </summary>
    public static DeletionSafetyReport AnalyzeDeletionSafety(
        IReadOnlyList<DuplicateGroup> groups,
        IReadOnlyDictionary<int, IReadOnlySet<DuplicateFileItem>> selectionsByGroupId)
    {
        int fullGroupDeletions = 0;
        int unverifiedRetentionFiles = 0;
        var permanentRequired = new List<string>();
        var localRecycle = new List<string>();

        var groupById = groups.ToDictionary(static g => g.GroupId);

        foreach (var kv in selectionsByGroupId)
        {
            if (!groupById.TryGetValue(kv.Key, out var group) || kv.Value.Count == 0)
            {
                continue;
            }

            var selected = kv.Value;
            bool leavesAtLeastOne = CanSafelySelectForRemoval(group, selected);
            if (!leavesAtLeastOne)
            {
                fullGroupDeletions++;
            }

            bool hasConfirmedExactRetention =
                group.ComparisonMode == DuplicateComparisonMode.FullCheck && leavesAtLeastOne;

            foreach (var item in selected)
            {
                var fullPath = item.GetFullPath();
                if (!hasConfirmedExactRetention)
                {
                    unverifiedRetentionFiles++;
                }

                if (LongPathHelper.IsNetworkPath(fullPath))
                {
                    permanentRequired.Add(fullPath);
                }
                else
                {
                    localRecycle.Add(fullPath);
                }
            }
        }

        return new DeletionSafetyReport(
            fullGroupDeletions,
            unverifiedRetentionFiles,
            permanentRequired,
            localRecycle);
    }

    public Task<RecycleBatchResult> MoveDuplicatesToRecycleBinAsync(
        IReadOnlyList<DuplicateGroup> groups,
        IReadOnlyDictionary<int, IReadOnlySet<DuplicateFileItem>> selectionsByGroupId,
        CancellationToken cancellationToken = default,
        bool allowDeleteAllInGroupWithWarning = false,
        bool allowPermanentDeleteForNetwork = false)
    {
        var requests = new List<RecycleFileRequest>();
        var preRejected = new List<RecycleItemResult>();

        var groupById = groups.ToDictionary(static g => g.GroupId);

        foreach (var kv in selectionsByGroupId)
        {
            if (!groupById.TryGetValue(kv.Key, out var group))
            {
                continue;
            }

            var selected = kv.Value;
            if (selected.Count == 0)
            {
                continue;
            }

            if (!allowDeleteAllInGroupWithWarning && !CanSafelySelectForRemoval(group, selected))
            {
                foreach (var item in selected)
                {
                    preRejected.Add(new RecycleItemResult(
                        item.GetFullPath(),
                        RecycleItemStatus.RejectedLastCopyGuard,
                        "各グループに最低1つの実体ファイルを残す必要があるため中止しました。"));
                }
                continue;
            }

            foreach (var item in selected)
            {
                var path = item.GetFullPath();
                bool isNet = LongPathHelper.IsNetworkPath(path);
                requests.Add(new RecycleFileRequest(
                    FullPath: path,
                    ExpectedSize: item.Size,
                    ExpectedLastWriteTimeUtc: item.LastWriteTimeUtc,
                    DuplicateGroupId: group.GroupId,
                    IsDirectory: false,
                    ExpectedPhysicalId: item.PhysicalId,
                    AllowPermanentDelete: isNet && allowPermanentDeleteForNetwork));
            }
        }

        return MoveToRecycleBinInternalAsync(requests, preRejected, cancellationToken);
    }

    public Task<RecycleBatchResult> MoveToRecycleBinAsync(
        IReadOnlyList<RecycleFileRequest> requests,
        CancellationToken cancellationToken = default)
    {
        return MoveToRecycleBinInternalAsync(requests, [], cancellationToken);
    }

    private Task<RecycleBatchResult> MoveToRecycleBinInternalAsync(
        IReadOnlyList<RecycleFileRequest> requests,
        List<RecycleItemResult> preResults,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            var results = new List<RecycleItemResult>(preResults.Count + requests.Count);
            results.AddRange(preResults);

            foreach (var req in requests)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var path = req.FullPath;
                bool isNetwork = LongPathHelper.IsNetworkPath(path);

                // Rule 1: Network / UNC paths cannot use Recycle Bin; require explicit AllowPermanentDelete confirmation.
                if (isNetwork && !req.AllowPermanentDelete)
                {
                    results.Add(new RecycleItemResult(
                        path,
                        RecycleItemStatus.RejectedNetworkPath,
                        "ネットワーク共有上のファイルはゴミ箱に対応していません。完全削除には明示的な確認が必要です。"));
                    continue;
                }

                var ioPath = LongPathHelper.ToSafeIoPath(path);

                // Rule 2: TOCTOU re-validation immediately before deletion (existence, size, timestamp, and physical ID).
                if (req.IsDirectory)
                {
                    if (!Directory.Exists(ioPath))
                    {
                        results.Add(new RecycleItemResult(
                            path,
                            RecycleItemStatus.SkippedVanished,
                            "対象フォルダは既に存在しません。"));
                        continue;
                    }
                }
                else
                {
                    if (!File.Exists(ioPath))
                    {
                        results.Add(new RecycleItemResult(
                            path,
                            RecycleItemStatus.SkippedVanished,
                            "対象ファイルは既に移動または削除されています。"));
                        continue;
                    }

                    try
                    {
                        var fi = new FileInfo(ioPath);
                        if (req.ExpectedSize.HasValue && fi.Length != req.ExpectedSize.Value)
                        {
                            results.Add(new RecycleItemResult(
                                path,
                                RecycleItemStatus.SkippedModifiedToctou,
                                $"スキャン後にファイルサイズが変更されたため中止しました（検出時: {req.ExpectedSize.Value} B / 現在: {fi.Length} B）。"));
                            continue;
                        }

                        if (req.ExpectedLastWriteTimeUtc.HasValue)
                        {
                            var diffMs = Math.Abs((fi.LastWriteTimeUtc - req.ExpectedLastWriteTimeUtc.Value).TotalMilliseconds);
                            if (diffMs > 10.0)
                            {
                                results.Add(new RecycleItemResult(
                                    path,
                                    RecycleItemStatus.SkippedModifiedToctou,
                                    "スキャン後にファイルが更新されたため中止しました（TOCTOU保護）。"));
                                continue;
                            }
                        }

                        if (req.ExpectedPhysicalId.HasValue && !isNetwork)
                        {
                            var currentPhys = HardLinkChecker.TryGetPhysicalId(path);
                            if (currentPhys.HasValue && currentPhys.Value != req.ExpectedPhysicalId.Value)
                            {
                                results.Add(new RecycleItemResult(
                                    path,
                                    RecycleItemStatus.SkippedModifiedToctou,
                                    "スキャン後にファイル実体が差し替わったため中止しました（File ID不一致）。"));
                                continue;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        results.Add(new RecycleItemResult(path, RecycleItemStatus.Failed, ex.Message));
                        continue;
                    }
                }

                // Rule 3: Explicit permanent delete (only when explicitly confirmed by user) OR strict Recycle Bin only.
                if (req.AllowPermanentDelete)
                {
                    try
                    {
                        _permanentDeleteProvider.DeletePermanently(path, req.IsDirectory);
                        results.Add(new RecycleItemResult(path, RecycleItemStatus.PermanentlyDeleted, "完全削除しました。"));
                    }
                    catch (Exception ex)
                    {
                        results.Add(new RecycleItemResult(path, RecycleItemStatus.Failed, ex.Message));
                    }
                }
                else
                {
                    try
                    {
                        _recycleBinProvider.MoveToRecycleBin(path);
                        results.Add(new RecycleItemResult(path, RecycleItemStatus.Recycled, "ゴミ箱へ移動しました。"));
                    }
                    catch (IOException ex)
                    {
                        results.Add(new RecycleItemResult(path, RecycleItemStatus.RecycleBinUnavailable, ex.Message));
                    }
                    catch (COMException ex)
                    {
                        results.Add(new RecycleItemResult(path, RecycleItemStatus.RecycleBinUnavailable, ex.Message));
                    }
                    catch (Exception ex)
                    {
                        results.Add(new RecycleItemResult(path, RecycleItemStatus.Failed, ex.Message));
                    }
                }
            }

            return new RecycleBatchResult(results);
        }, cancellationToken);
    }

    public static void OpenInExplorer(string path, bool selectItem = true)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var cleanPath = LongPathHelper.StripExtendedPrefix(path);
        string arguments = selectItem
            ? $"/select,\"{cleanPath}\""
            : $"\"{cleanPath}\"";

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = arguments,
            UseShellExecute = true
        });
    }

    public static void OpenFileWithDefaultApp(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var cleanPath = LongPathHelper.StripExtendedPrefix(path);
        Process.Start(new ProcessStartInfo
        {
            FileName = cleanPath,
            UseShellExecute = true
        });
    }
}
