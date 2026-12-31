namespace DiskinfoGarden.Core.Models;

public enum StorageType
{
    Unknown = 0,
    LocalSsd,
    LocalHdd,
    NetworkSmb,
    Removable
}

public sealed record StorageProfile(
    StorageType StorageType,
    string ResourceKey,
    int EnumerationConcurrency,
    int HashConcurrency,
    int ReadBufferSizeBytes,
    bool IsNetwork);

public sealed record DriveSummary(
    string Path,
    string VolumeLabel,
    long TotalBytes,
    long UsedBytes,
    long FreeBytes,
    long AvailableBytes,
    StorageType StorageType,
    string DriveFormat,
    bool IsReady,
    bool IsNetwork)
{
    public double UsedRatio => TotalBytes > 0 ? Math.Clamp((double)UsedBytes / TotalBytes, 0.0, 1.0) : 0.0;
    public double FreeRatio => TotalBytes > 0 ? Math.Clamp((double)FreeBytes / TotalBytes, 0.0, 1.0) : 0.0;
}

public sealed record ScanTarget(
    string OriginalPath,
    string NormalizedPath,
    StorageProfile StorageProfile);
