namespace DiskinfoGarden.Core.Models;

public enum ScanIssueKind
{
    AccessDenied,
    Vanished,
    Locked,
    CloudPlaceholder,
    ReparsePoint,
    NetworkError,
    PathTooLong,
    Other
}

public sealed record ScanIssue(
    DateTime TimestampUtc,
    string Path,
    ScanIssueKind Kind,
    string Message);

public sealed record ScanProgress(
    string Phase,
    long ScannedFileCount,
    long ScannedDirectoryCount,
    long ScannedBytes,
    string CurrentPath,
    int IssueCount,
    TimeSpan Elapsed,
    long ProcessedCandidates = 0,
    long TotalCandidates = 0)
{
    public double? StageProgressRatio =>
        TotalCandidates > 0 ? Math.Clamp((double)ProcessedCandidates / TotalCandidates, 0.0, 1.0) : null;
}

public sealed record DiskAnalysisResult(
    DriveSummary DriveSummary,
    DirectoryNode RootNode,
    long ScannedBytes,
    long ScannedFileCount,
    long ScannedDirectoryCount,
    IReadOnlyList<ScanIssue> Issues,
    TimeSpan Elapsed,
    bool WasCancelled,
    bool AbortedByNetworkFailure,
    bool IsDriveRootScan,
    DateTime ScannedAtUtc = default)
{
    public long UnmeasuredOrSystemBytes =>
        IsDriveRootScan && DriveSummary.UsedBytes > ScannedBytes
            ? DriveSummary.UsedBytes - ScannedBytes
            : 0;
}
