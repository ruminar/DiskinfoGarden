using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Settings;

namespace DiskinfoGarden.Core.IO;

public sealed class StorageProfileDetector
{
    private readonly ConcurrentDictionary<string, StorageProfile> _cache = new(StringComparer.OrdinalIgnoreCase);

    public StorageProfile DetectProfile(string path, AppSettings? settings = null)
    {
        var normalized = LongPathHelper.NormalizeDirectoryPath(path);
        var cacheKey = GetProfileCacheKey(normalized);

        var baseProfile = _cache.GetOrAdd(cacheKey, _ => DetectBaseProfile(normalized));
        return ApplyConcurrencyOverride(baseProfile, settings);
    }

    public DriveSummary GetDriveSummary(string path)
    {
        var normalized = LongPathHelper.NormalizeDirectoryPath(path);
        bool isUnc = LongPathHelper.IsUncPath(normalized);
        bool isNetwork = LongPathHelper.IsNetworkPath(normalized);
        var profile = DetectProfile(normalized);

        long totalBytes = 0;
        long freeBytes = 0;
        long availableBytes = 0;
        bool isReady = false;
        string volumeLabel = string.Empty;
        string driveFormat = string.Empty;

        var queryPath = normalized;
        if (!queryPath.EndsWith(Path.DirectorySeparatorChar))
        {
            queryPath += Path.DirectorySeparatorChar;
        }

        if (Win32Native.GetDiskFreeSpaceExW(
            LongPathHelper.ToSafeIoPath(queryPath),
            out ulong avail,
            out ulong total,
            out ulong free))
        {
            availableBytes = (long)Math.Min(avail, long.MaxValue);
            totalBytes = (long)Math.Min(total, long.MaxValue);
            freeBytes = (long)Math.Min(free, long.MaxValue);
            isReady = true;
        }

        if (!isUnc)
        {
            try
            {
                var root = Path.GetPathRoot(normalized);
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root);
                    if (di.IsReady)
                    {
                        isReady = true;
                        volumeLabel = di.VolumeLabel;
                        driveFormat = di.DriveFormat;
                        if (totalBytes == 0)
                        {
                            totalBytes = di.TotalSize;
                            freeBytes = di.TotalFreeSpace;
                            availableBytes = di.AvailableFreeSpace;
                        }
                    }
                }
            }
            catch
            {
                // Ignore DriveInfo query errors; rely on GetDiskFreeSpaceExW.
            }
        }
        else
        {
            volumeLabel = LongPathHelper.TryGetUncShareRoot(normalized) ?? normalized;
            driveFormat = "SMB";
        }

        var usedBytes = Math.Max(0, totalBytes - freeBytes);
        return new DriveSummary(
            Path: normalized,
            VolumeLabel: volumeLabel,
            TotalBytes: totalBytes,
            UsedBytes: usedBytes,
            FreeBytes: freeBytes,
            AvailableBytes: availableBytes,
            StorageType: profile.StorageType,
            DriveFormat: driveFormat,
            IsReady: isReady,
            IsNetwork: isNetwork);
    }

    public IReadOnlyList<DriveSummary> GetAvailableDrives()
    {
        var results = new List<DriveSummary>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network))
                {
                    continue;
                }

                results.Add(GetDriveSummary(drive.RootDirectory.FullName));
            }
            catch
            {
                // Skip inaccessible or disconnected drives.
            }
        }

        return results;
    }

    private static string GetProfileCacheKey(string normalizedPath)
    {
        if (LongPathHelper.IsUncPath(normalizedPath))
        {
            return (LongPathHelper.TryGetUncShareRoot(normalizedPath) ?? normalizedPath).ToLowerInvariant();
        }

        var root = Path.GetPathRoot(normalizedPath);
        return (root ?? normalizedPath).ToLowerInvariant();
    }

    private static StorageProfile DetectBaseProfile(string normalizedPath)
    {
        int cpu = Environment.ProcessorCount;

        if (LongPathHelper.IsUncPath(normalizedPath))
        {
            var share = LongPathHelper.TryGetUncShareRoot(normalizedPath) ?? normalizedPath;
            return new StorageProfile(
                StorageType: StorageType.NetworkSmb,
                ResourceKey: $"smb:{share.ToLowerInvariant()}",
                EnumerationConcurrency: Math.Clamp(cpu, 4, 6),
                HashConcurrency: 2,
                ReadBufferSizeBytes: 1024 * 1024,
                IsNetwork: true);
        }

        var root = Path.GetPathRoot(normalizedPath);
        if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
        {
            return CreateHddFallbackProfile($"vol:{normalizedPath.ToLowerInvariant()}");
        }

        char driveLetter = char.ToUpperInvariant(root[0]);
        DriveType driveType = DriveType.Unknown;
        try
        {
            driveType = new DriveInfo(root).DriveType;
        }
        catch
        {
            // Fall through to safe default.
        }

        if (driveType == DriveType.Network)
        {
            return new StorageProfile(
                StorageType: StorageType.NetworkSmb,
                ResourceKey: $"netdrive:{driveLetter}",
                EnumerationConcurrency: Math.Clamp(cpu, 4, 6),
                HashConcurrency: 2,
                ReadBufferSizeBytes: 1024 * 1024,
                IsNetwork: true);
        }

        int? physicalDiskNumber = TryGetPhysicalDiskNumber(driveLetter);
        string resourceKey = physicalDiskNumber.HasValue
            ? $"disk:{physicalDiskNumber.Value}"
            : $"vol:{driveLetter}";

        if (driveType == DriveType.Removable)
        {
            return new StorageProfile(
                StorageType: StorageType.Removable,
                ResourceKey: resourceKey,
                EnumerationConcurrency: 2,
                HashConcurrency: 1,
                ReadBufferSizeBytes: 1024 * 1024,
                IsNetwork: false);
        }

        bool? hasSeekPenalty = TryQuerySeekPenalty(driveLetter, physicalDiskNumber);
        if (hasSeekPenalty == false)
        {
            return new StorageProfile(
                StorageType: StorageType.LocalSsd,
                ResourceKey: resourceKey,
                EnumerationConcurrency: Math.Clamp(cpu, 2, 8),
                HashConcurrency: Math.Clamp(cpu / 2, 2, 6),
                ReadBufferSizeBytes: 512 * 1024,
                IsNetwork: false);
        }

        // True (HDD) or null (indeterminate) => safe HDD profile
        return CreateHddFallbackProfile(resourceKey);
    }

    private static StorageProfile CreateHddFallbackProfile(string resourceKey) =>
        new(
            StorageType: StorageType.LocalHdd,
            ResourceKey: resourceKey,
            EnumerationConcurrency: 2,
            HashConcurrency: 1,
            ReadBufferSizeBytes: 1024 * 1024,
            IsNetwork: false);

    private static StorageProfile ApplyConcurrencyOverride(StorageProfile profile, AppSettings? settings)
    {
        if (settings is null || settings.IoConcurrencyMode == IoConcurrencyMode.Auto)
        {
            return profile;
        }

        if (settings.IoConcurrencyMode == IoConcurrencyMode.LowLoad)
        {
            return profile with
            {
                EnumerationConcurrency = 1,
                HashConcurrency = 1
            };
        }

        return profile with
        {
            EnumerationConcurrency = Math.Clamp(settings.CustomEnumerationConcurrency, 1, 32),
            HashConcurrency = Math.Clamp(settings.CustomHashConcurrency, 1, 32)
        };
    }

    private static int? TryGetPhysicalDiskNumber(char driveLetter)
    {
        var volumePath = $@"\\.\{driveLetter}:";
        using var handle = Win32Native.CreateFileW(
            volumePath,
            0,
            Win32Native.FILE_SHARE_READ | Win32Native.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Native.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return null;
        }

        if (Win32Native.DeviceIoControl(
            handle,
            Win32Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
            IntPtr.Zero,
            0,
            out Win32Native.VOLUME_DISK_EXTENTS extents,
            Marshal.SizeOf<Win32Native.VOLUME_DISK_EXTENTS>(),
            out _,
            IntPtr.Zero) && extents.NumberOfDiskExtents > 0)
        {
            return (int)extents.FirstDiskNumber;
        }

        return null;
    }

    private static bool? TryQuerySeekPenalty(char driveLetter, int? physicalDiskNumber)
    {
        // Try PhysicalDrive first if disk number was resolved, then fall back to volume handle.
        if (physicalDiskNumber.HasValue)
        {
            var result = QuerySeekPenaltyOnDevice($@"\\.\PhysicalDrive{physicalDiskNumber.Value}");
            if (result.HasValue)
            {
                return result;
            }
        }

        return QuerySeekPenaltyOnDevice($@"\\.\{driveLetter}:");
    }

    private static bool? QuerySeekPenaltyOnDevice(string devicePath)
    {
        using var handle = Win32Native.CreateFileW(
            devicePath,
            0,
            Win32Native.FILE_SHARE_READ | Win32Native.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Native.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return null;
        }

        var query = new Win32Native.STORAGE_PROPERTY_QUERY
        {
            PropertyId = Win32Native.StorageDeviceSeekPenaltyProperty,
            QueryType = Win32Native.PropertyStandardQuery,
            AdditionalParameters = 0
        };

        if (Win32Native.DeviceIoControl(
            handle,
            Win32Native.IOCTL_STORAGE_QUERY_PROPERTY,
            ref query,
            Marshal.SizeOf<Win32Native.STORAGE_PROPERTY_QUERY>(),
            out Win32Native.DEVICE_SEEK_PENALTY_DESCRIPTOR descriptor,
            Marshal.SizeOf<Win32Native.DEVICE_SEEK_PENALTY_DESCRIPTOR>(),
            out _,
            IntPtr.Zero))
        {
            return descriptor.IncursSeekPenalty;
        }

        return null;
    }
}

public sealed class StorageThrottlePool : IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _semaphores = new(StringComparer.OrdinalIgnoreCase);

    public SemaphoreSlim GetSemaphore(string resourceKey, int maxConcurrency)
    {
        int clamped = Math.Max(1, maxConcurrency);
        return _semaphores.GetOrAdd(resourceKey, _ => new SemaphoreSlim(clamped, clamped));
    }

    public void Dispose()
    {
        foreach (var sem in _semaphores.Values)
        {
            sem.Dispose();
        }
        _semaphores.Clear();
    }
}
