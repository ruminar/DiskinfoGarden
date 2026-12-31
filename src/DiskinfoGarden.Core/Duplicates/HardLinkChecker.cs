using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Models;

namespace DiskinfoGarden.Core.Duplicates;

public sealed class HardLinkChecker
{
    public static FilePhysicalId? TryGetPhysicalId(string filePath)
    {
        var ioPath = LongPathHelper.ToSafeIoPath(filePath);
        using var handle = Win32Native.CreateFileW(
            ioPath,
            0,
            Win32Native.FILE_SHARE_READ | Win32Native.FILE_SHARE_WRITE | Win32Native.FILE_SHARE_DELETE,
            IntPtr.Zero,
            Win32Native.OPEN_EXISTING,
            Win32Native.FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return null;
        }

        if (!Win32Native.GetFileInformationByHandle(handle, out var info))
        {
            return null;
        }

        ulong fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
        if (info.dwVolumeSerialNumber == 0 && fileIndex == 0)
        {
            return null;
        }

        return new FilePhysicalId(info.dwVolumeSerialNumber, fileIndex);
    }

    public (int DistinctPhysicalCount, bool HasHardLinks) AnalyzeGroup(IReadOnlyList<DuplicateFileItem> items)
    {
        if (items.Count <= 1)
        {
            return (items.Count, false);
        }

        // Only inspect when multiple files exist on the same volume root (e.g. local C:\ or same share).
        var volumeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < items.Count; i++)
        {
            var root = GetVolumeKey(items[i].GetFullPath());
            volumeCounts[root] = volumeCounts.GetValueOrDefault(root) + 1;
        }

        var physicalMap = new Dictionary<FilePhysicalId, List<DuplicateFileItem>>();
        int unmappedCount = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var root = GetVolumeKey(item.GetFullPath());

            if (volumeCounts[root] < 2 || item.IsNetwork)
            {
                unmappedCount++;
                continue;
            }

            var physId = TryGetPhysicalId(item.GetFullPath());
            item.PhysicalId = physId;
            if (!physId.HasValue)
            {
                unmappedCount++;
                continue;
            }

            if (!physicalMap.TryGetValue(physId.Value, out var list))
            {
                list = [];
                physicalMap[physId.Value] = list;
            }
            list.Add(item);
        }

        bool hasHardLinks = false;
        int nextHardLinkGroupId = 1;

        foreach (var kv in physicalMap)
        {
            if (kv.Value.Count > 1)
            {
                hasHardLinks = true;
                int hlId = nextHardLinkGroupId++;
                foreach (var member in kv.Value)
                {
                    member.HardLinkGroupId = hlId;
                    member.IsHardLinkMember = true;
                }
            }
        }

        int distinctPhysicalCount = physicalMap.Count + unmappedCount;
        return (distinctPhysicalCount, hasHardLinks);
    }

    private static string GetVolumeKey(string fullPath)
    {
        if (LongPathHelper.IsUncPath(fullPath))
        {
            return LongPathHelper.TryGetUncShareRoot(fullPath) ?? fullPath;
        }

        return Path.GetPathRoot(fullPath) ?? string.Empty;
    }
}
