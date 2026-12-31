using System.Diagnostics;
using System.Runtime.InteropServices;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Models;

namespace DiskinfoGarden.Core.Operations;

public enum RecycleItemStatus
{
    Recycled,
    RejectedNetworkPath,
    RejectedLastCopyGuard,
    SkippedVanished,
    SkippedModifiedToctou,
    Failed
}

public sealed record RecycleFileRequest(
    string FullPath,
    long? ExpectedSize = null,
    DateTime? ExpectedLastWriteTimeUtc = null,
    int? DuplicateGroupId = null,
    bool IsDirectory = false);

public sealed record RecycleItemResult(
    string FullPath,
    RecycleItemStatus Status,
    string Message);

public sealed record RecycleBatchResult(
    IReadOnlyList<RecycleItemResult> Items)
{
    public int RecycledCount => Items.Count(static i => i.Status == RecycleItemStatus.Recycled);
    public int SkippedOrFailedCount => Items.Count - RecycledCount;
}

public interface IRecycleBinProvider
{
    /// <summary>
    /// Moves a local file or directory strictly to the Windows Recycle Bin.
    /// Must fail rather than permanently deleting if the Recycle Bin cannot accept the item.
    /// </summary>
    void MoveToRecycleBin(string localPath);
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
    private readonly IRecycleBinProvider _recycleBinProvider;

    public SafeFileOperator(IRecycleBinProvider? recycleBinProvider = null)
    {
        _recycleBinProvider = recycleBinProvider ?? new Win32RecycleBinProvider();
    }

    /// <summary>
    /// Enforces the invariant that at least one physically distinct copy remains unselected in a duplicate group.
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

    public Task<RecycleBatchResult> MoveDuplicatesToRecycleBinAsync(
        IReadOnlyList<DuplicateGroup> groups,
        IReadOnlyDictionary<int, IReadOnlySet<DuplicateFileItem>> selectionsByGroupId,
        CancellationToken cancellationToken = default)
    {
        var guardedRequests = new List<RecycleFileRequest>();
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

            if (!CanSafelySelectForRemoval(group, selected))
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
                guardedRequests.Add(new RecycleFileRequest(
                    FullPath: item.GetFullPath(),
                    ExpectedSize: item.Size,
                    ExpectedLastWriteTimeUtc: item.LastWriteTimeUtc,
                    DuplicateGroupId: group.GroupId,
                    IsDirectory: false));
            }
        }

        return MoveToRecycleBinInternalAsync(guardedRequests, preRejected, cancellationToken);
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

                // Rule 1: Never delete network / UNC / mapped network drive files.
                if (LongPathHelper.IsNetworkPath(path))
                {
                    results.Add(new RecycleItemResult(
                        path,
                        RecycleItemStatus.RejectedNetworkPath,
                        "ネットワーク共有上のファイルは誤削除防止のためアプリから削除できません。"));
                    continue;
                }

                var ioPath = LongPathHelper.ToSafeIoPath(path);

                // Rule 2: TOCTOU re-validation immediately before moving to Recycle Bin.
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
                    }
                    catch (Exception ex)
                    {
                        results.Add(new RecycleItemResult(path, RecycleItemStatus.Failed, ex.Message));
                        continue;
                    }
                }

                // Rule 3: Recycle Bin only (never permanent File.Delete).
                try
                {
                    _recycleBinProvider.MoveToRecycleBin(path);
                    results.Add(new RecycleItemResult(path, RecycleItemStatus.Recycled, "ゴミ箱へ移動しました。"));
                }
                catch (Exception ex)
                {
                    results.Add(new RecycleItemResult(path, RecycleItemStatus.Failed, ex.Message));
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
}
