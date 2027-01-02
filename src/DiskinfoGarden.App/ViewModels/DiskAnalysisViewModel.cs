using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskinfoGarden.App.Services;
using DiskinfoGarden.Core.Analysis;
using DiskinfoGarden.Core.Export;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Localization;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Operations;
using DiskinfoGarden.Core.Settings;
using Microsoft.Extensions.Logging;

namespace DiskinfoGarden.App.ViewModels;

public sealed class TargetDropdownItemViewModel
{
    public string Path { get; }
    public bool IsDrive { get; }
    public bool CanDelete => !IsDrive;
    public bool ShowTopDivider { get; }
    public bool IsCached { get; }
    public DriveSummary? DriveSummary { get; }

    public bool HasCapacityBar => DriveSummary is { TotalBytes: > 0 };

    public string DisplayTitle =>
        IsDrive && DriveSummary is not null && !string.IsNullOrWhiteSpace(DriveSummary.VolumeLabel)
            ? $"{Path} ({DriveSummary.VolumeLabel})"
            : Path;

    public string CapacityText =>
        DriveSummary is { TotalBytes: > 0 }
            ? LocalizationService.Instance.Format("Disk.FreeCapacityFormat", ByteSizeFormatter.Format(DriveSummary.FreeBytes), ByteSizeFormatter.Format(DriveSummary.TotalBytes))
            : string.Empty;

    public double UsedPercent => DriveSummary?.UsedRatio * 100.0 ?? 0.0;

    public string StorageBadge
    {
        get
        {
            if (DriveSummary is not null)
            {
                return DriveSummary.StorageType switch
                {
                    StorageType.LocalSsd => "SSD",
                    StorageType.LocalHdd => "HDD",
                    StorageType.NetworkSmb => "SMB",
                    StorageType.Removable => "USB",
                    _ => "DISK"
                };
            }

            return LongPathHelper.IsUncPath(Path) ? "SMB" : LocalizationService.Instance.Get("Disk.Badge.Folder");
        }
    }

    public TargetDropdownItemViewModel(
        string path,
        bool isDrive,
        DriveSummary? driveSummary,
        bool isCached,
        bool showTopDivider = false)
    {
        Path = path;
        IsDrive = isDrive;
        DriveSummary = driveSummary;
        IsCached = isCached;
        ShowTopDivider = showTopDivider;
    }

    public override string ToString() => Path;
}

public sealed partial class DirectoryTreeRowViewModel : ObservableObject
{
    public const double BarTrackWidth = 62.0;

    public DirectoryNode Node { get; }
    public int Depth { get; }
    public long RootTotalSize { get; }

    [ObservableProperty]
    private bool _isExpanded;

    public bool HasChildren => Node.Subdirectories.Count > 0;
    public Thickness IndentMargin => new(Depth * 18, 0, 4, 0);
    public string DisplayName => Node.Parent is null ? Node.Name : Node.Name;
    public string FullPath => Node.GetFullPath();
    public string FormattedSize => ByteSizeFormatter.Format(Node.TotalSize);
    public double ParentPercent => Node.ParentRatio * 100.0;
    public string ParentPercentText => $"{ParentPercent:F1}%";
    public double TotalPercent => Node.GetTotalRatio(RootTotalSize) * 100.0;
    public string TotalPercentText => $"{TotalPercent:F1}%";

    public long SubdirectoriesSize => Math.Max(0, Node.TotalSize - Node.DirectSize);
    public double DirectPercent => RootTotalSize > 0 ? Math.Clamp((double)Node.DirectSize / RootTotalSize, 0.0, 1.0) * 100.0 : 0.0;
    public double SubdirectoriesPercent => Math.Max(0.0, TotalPercent - DirectPercent);

    public double TotalBarWidth => BarTrackWidth * (TotalPercent / 100.0);
    public double DirectBarWidth => BarTrackWidth * (DirectPercent / 100.0);
    public double SubdirBarWidth => Math.Max(0.0, TotalBarWidth - DirectBarWidth);

    public string BarToolTip =>
        LocalizationService.Instance.Format(
            "Disk.BarToolTipFormat",
            TotalPercent,
            FormattedSize,
            DirectPercent,
            ByteSizeFormatter.Format(Node.DirectSize),
            SubdirectoriesPercent,
            ByteSizeFormatter.Format(SubdirectoriesSize));

    public string FileCountText => $"{Node.TotalFileCount:N0}";
    public string ToggleGlyph => HasChildren ? (IsExpanded ? "▾" : "▸") : " ";

    public DirectoryTreeRowViewModel(DirectoryNode node, int depth, long rootTotalSize, bool isExpanded = false)
    {
        Node = node;
        Depth = depth;
        RootTotalSize = rootTotalSize;
        _isExpanded = isExpanded;
    }

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ToggleGlyph));
}

public sealed class FolderDetailItemViewModel
{
    public const double BarTrackWidth = 56.0;

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public string TypeLabel { get; }
    public long SizeBytes { get; }
    public long FolderTotalSizeBytes { get; }
    public long MaxItemSizeBytes { get; }
    public string FormattedSize => ByteSizeFormatter.Format(SizeBytes);
    public double RatioPercent { get; }
    public string RatioPercentText => $"{RatioPercent:F1}%";
    public double RelativeToMaxPercent =>
        MaxItemSizeBytes > 0 ? Math.Clamp((double)SizeBytes / MaxItemSizeBytes, 0.0, 1.0) * 100.0 : 0.0;
    public double RatioBarWidth =>
        SizeBytes <= 0 || Math.Round(RatioPercent, 1, MidpointRounding.AwayFromZero) <= 0.0
            ? 0.0
            : Math.Min(BarTrackWidth, Math.Max(1.5, BarTrackWidth * (RatioPercent / 100.0)));
    public double RelativeToMaxBarWidth =>
        SizeBytes <= 0 || Math.Round(RelativeToMaxPercent, 1, MidpointRounding.AwayFromZero) <= 0.0
            ? 0.0
            : Math.Min(BarTrackWidth, Math.Max(1.5, BarTrackWidth * (RelativeToMaxPercent / 100.0)));
    public string RatioToolTip =>
        LocalizationService.Instance.Format(
            "Disk.RatioToolTipFormat",
            ByteSizeFormatter.Format(FolderTotalSizeBytes),
            RatioPercent,
            FormattedSize,
            ByteSizeFormatter.Format(MaxItemSizeBytes),
            RelativeToMaxPercent);
    public DateTime LastWriteTimeLocal { get; }
    public string LastWriteText => LastWriteTimeLocal == default ? string.Empty : LastWriteTimeLocal.ToString("yyyy-MM-dd HH:mm");
    public DateTime LastWriteTimeUtc { get; }
    public bool IsNetwork { get; }
    public bool CanRecycle => !IsNetwork;
    public DirectoryNode? DirectoryNode { get; }

    public FolderDetailItemViewModel(DirectoryNode dir, long parentTotalSize, long maxItemSize, bool isNetwork)
    {
        DirectoryNode = dir;
        Name = dir.Name;
        FullPath = dir.GetFullPath();
        IsDirectory = true;
        TypeLabel = LocalizationService.Instance.Get("Disk.Type.Folder");
        SizeBytes = dir.TotalSize;
        FolderTotalSizeBytes = parentTotalSize;
        MaxItemSizeBytes = maxItemSize;
        RatioPercent = parentTotalSize > 0 ? Math.Clamp((double)dir.TotalSize / parentTotalSize, 0.0, 1.0) * 100.0 : 0.0;
        LastWriteTimeUtc = dir.LastWriteTimeUtc;
        LastWriteTimeLocal = dir.LastWriteTimeUtc == default ? default : dir.LastWriteTimeUtc.ToLocalTime();
        IsNetwork = isNetwork;
    }

    public FolderDetailItemViewModel(FileEntry file, string parentDirPath, long parentTotalSize, long maxItemSize, bool isNetwork)
    {
        Name = file.Name;
        FullPath = Path.Combine(parentDirPath, file.Name);
        IsDirectory = false;
        var ext = Path.GetExtension(file.Name);
        TypeLabel = string.IsNullOrEmpty(ext) ? LocalizationService.Instance.Get("Disk.Type.File") : ext.TrimStart('.').ToUpperInvariant();
        SizeBytes = file.Size;
        FolderTotalSizeBytes = parentTotalSize;
        MaxItemSizeBytes = maxItemSize;
        RatioPercent = parentTotalSize > 0 ? Math.Clamp((double)file.Size / parentTotalSize, 0.0, 1.0) * 100.0 : 0.0;
        LastWriteTimeUtc = file.LastWriteTimeUtc;
        LastWriteTimeLocal = file.LastWriteTimeUtc == default ? default : file.LastWriteTimeUtc.ToLocalTime();
        IsNetwork = isNetwork;
    }
}

public sealed partial class DiskAnalysisViewModel : ObservableObject
{
    private readonly StorageProfileDetector _profileDetector;
    private readonly DiskUsageAnalyzer _analyzer;
    private readonly SafeFileOperator _safeFileOperator;
    private readonly IDialogService _dialogService;
    private readonly IClipboardService _clipboardService;
    private readonly ILogger<DiskAnalysisViewModel> _logger;
    private readonly Func<AppSettings> _getSettings;
    private readonly Action _onSaveSettings;
    private readonly Action<string> _onAddToDuplicateFinder;
    private readonly Action<ScanProgress, bool> _onStatusUpdated;
    private readonly Action<IReadOnlyList<ScanIssue>> _onIssuesUpdated;

    private CancellationTokenSource? _cts;
    private DiskAnalysisResult? _lastResult;
    private readonly DiskAnalysisCache _cache = new();
    private readonly List<DriveSummary> _detectedDrives = [];
    private bool _suppressPathAutoRestore;

    public ObservableCollection<TargetDropdownItemViewModel> TargetItems { get; } = [];
    public ObservableCollection<DirectoryTreeRowViewModel> TreeRows { get; } = [];
    public ObservableCollection<FolderDetailItemViewModel> DetailItems { get; } = [];

    [ObservableProperty]
    private string _targetPath = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartAnalysisCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelAnalysisCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    private bool _isScanning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    private bool _hasResult;

    [ObservableProperty]
    private DirectoryTreeRowViewModel? _selectedTreeRow;

    [ObservableProperty]
    private FolderDetailItemViewModel? _selectedDetailItem;

    // Capacity Summary Properties
    [ObservableProperty] private string _summaryTotalText = "-";
    [ObservableProperty] private string _summaryUsedText = "-";
    [ObservableProperty] private string _summaryFreeText = "-";
    [ObservableProperty] private string _summaryFreePercentText = "-";
    [ObservableProperty] private string _summaryScannedText = "-";
    [ObservableProperty] private string _summaryUnmeasuredText = "-";
    [ObservableProperty] private double _summaryUsedPercent;
    [ObservableProperty] private double _summaryScannedPercent;
    [ObservableProperty] private string _summaryStorageBadge = string.Empty;
    [ObservableProperty] private string _selectedFolderHeader = LocalizationService.Instance.Get("Disk.SelectFolderPrompt");
    [ObservableProperty] private bool _splitDirectAndSubdirBar;
    [ObservableProperty] private bool _scaleDetailBarByMaxItem;
    [ObservableProperty] private string _lastScanText = "-";
    [ObservableProperty] private bool _isShowingCachedResult;
    [ObservableProperty] private bool _isCurrentResultCached;
    [ObservableProperty] private int _cachedEntryCount;

    public bool HasCachedEntries => CachedEntryCount > 0;
    public string ClearCacheButtonText => LocalizationService.Instance.Format("Disk.ClearCacheFormat", CachedEntryCount);
    public bool ShowCacheStatusBadge => IsShowingCachedResult || IsCurrentResultCached;
    public string CacheStatusBadgeText => IsShowingCachedResult
        ? LocalizationService.Instance.Get("Disk.Badge.CacheShowing")
        : IsCurrentResultCached
            ? LocalizationService.Instance.Get("Disk.Badge.Cached")
            : string.Empty;

    partial void OnIsShowingCachedResultChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCacheStatusBadge));
        OnPropertyChanged(nameof(CacheStatusBadgeText));
    }

    partial void OnIsCurrentResultCachedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCacheStatusBadge));
        OnPropertyChanged(nameof(CacheStatusBadgeText));
    }

    partial void OnCachedEntryCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasCachedEntries));
        OnPropertyChanged(nameof(ClearCacheButtonText));
        ClearAllCachesCommand.NotifyCanExecuteChanged();
    }

    public DiskAnalysisViewModel(
        StorageProfileDetector profileDetector,
        DiskUsageAnalyzer analyzer,
        SafeFileOperator safeFileOperator,
        IDialogService dialogService,
        IClipboardService clipboardService,
        ILogger<DiskAnalysisViewModel> logger,
        Func<AppSettings> getSettings,
        Action onSaveSettings,
        Action<string> onAddToDuplicateFinder,
        Action<ScanProgress, bool> onStatusUpdated,
        Action<IReadOnlyList<ScanIssue>> onIssuesUpdated)
    {
        _profileDetector = profileDetector;
        _analyzer = analyzer;
        _safeFileOperator = safeFileOperator;
        _dialogService = dialogService;
        _clipboardService = clipboardService;
        _logger = logger;
        _getSettings = getSettings;
        _onSaveSettings = onSaveSettings;
        _onAddToDuplicateFinder = onAddToDuplicateFinder;
        _onStatusUpdated = onStatusUpdated;
        _onIssuesUpdated = onIssuesUpdated;

        var settings = getSettings();
        _splitDirectAndSubdirBar = settings.SplitTreeBarByDirectAndSubdir;
        _scaleDetailBarByMaxItem = settings.ScaleDetailBarByMaxItem;
        LocalizationService.Instance.LanguageChanged += (_, _) => OnLanguageChanged();
        RefreshDrives();
    }

    private void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(ClearCacheButtonText));
        OnPropertyChanged(nameof(CacheStatusBadgeText));
        RebuildTargetItems();
        if (_lastResult is not null && !_lastResult.IsDriveRootScan)
        {
            SummaryUnmeasuredText = LocalizationService.Instance.Get("Disk.Summary.SubfolderScope");
        }
        LoadDetailItemsForNode(SelectedTreeRow?.Node);
    }

    public void SyncRecentPathsFromSettings()
    {
        RebuildTargetItems();
    }

    private void RebuildTargetItems()
    {
        var currentText = TargetPath;
        _suppressPathAutoRestore = true;
        try
        {
            TargetItems.Clear();

            var drivePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var drive in _detectedDrives)
            {
                drivePaths.Add(LongPathHelper.NormalizeDirectoryPath(drive.Path));
                bool isCached = _cache.Contains(drive.Path);
                TargetItems.Add(new TargetDropdownItemViewModel(
                    path: drive.Path,
                    isDrive: true,
                    driveSummary: drive,
                    isCached: isCached,
                    showTopDivider: false));
            }

            bool addedFirstSaved = false;
            foreach (var saved in _getSettings().RecentPaths)
            {
                if (string.IsNullOrWhiteSpace(saved))
                {
                    continue;
                }

                string norm;
                try
                {
                    norm = LongPathHelper.NormalizeDirectoryPath(saved);
                }
                catch
                {
                    norm = saved.Trim();
                }

                if (drivePaths.Contains(norm))
                {
                    continue;
                }

                bool isCached = _cache.TryGet(saved, out var cachedResult);
                DriveSummary? summary = cachedResult?.DriveSummary;

                TargetItems.Add(new TargetDropdownItemViewModel(
                    path: saved,
                    isDrive: false,
                    driveSummary: summary,
                    isCached: isCached,
                    showTopDivider: !addedFirstSaved && _detectedDrives.Count > 0));
                addedFirstSaved = true;
            }

            if (TargetPath != currentText)
            {
                TargetPath = currentText;
            }
        }
        finally
        {
            _suppressPathAutoRestore = false;
        }
    }

    public void RememberPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var trimmed = path.Trim();
        var settings = _getSettings();
        settings.AddRecentPath(trimmed);
        RebuildTargetItems();
        _onSaveSettings();
    }

    public void RemoveRecentPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var settings = _getSettings();
        if (!settings.RemoveRecentPath(path))
        {
            return;
        }

        RebuildTargetItems();
        _onSaveSettings();
    }

    partial void OnSplitDirectAndSubdirBarChanged(bool value)
    {
        _getSettings().SplitTreeBarByDirectAndSubdir = value;
    }

    partial void OnScaleDetailBarByMaxItemChanged(bool value)
    {
        _getSettings().ScaleDetailBarByMaxItem = value;
    }

    partial void OnSelectedTreeRowChanged(DirectoryTreeRowViewModel? value)
    {
        LoadDetailItemsForNode(value?.Node);
    }

    [RelayCommand]
    private void RefreshDrives()
    {
        _detectedDrives.Clear();
        foreach (var drive in _profileDetector.GetAvailableDrives())
        {
            _detectedDrives.Add(drive);
        }

        RebuildTargetItems();

        if (string.IsNullOrWhiteSpace(TargetPath) && _detectedDrives.Count > 0)
        {
            var firstDrive = _detectedDrives[0];
            _suppressPathAutoRestore = true;
            try
            {
                TargetPath = firstDrive.Path;
            }
            finally
            {
                _suppressPathAutoRestore = false;
            }

            if (_cache.TryGet(firstDrive.Path, out var cached))
            {
                RestoreCachedResult(cached);
            }
            else
            {
                ClearDisplayedResult(firstDrive);
            }
        }
    }

    [RelayCommand]
    private void BrowseFolder()
    {
        var selected = _dialogService.BrowseFolder(TargetPath, LocalizationService.Instance.Get("Disk.Dialog.BrowseTitle"));
        if (!string.IsNullOrWhiteSpace(selected))
        {
            RememberPath(selected);
            _suppressPathAutoRestore = true;
            try
            {
                TargetPath = selected;
            }
            finally
            {
                _suppressPathAutoRestore = false;
            }
            OnTargetItemSelected(selected);
        }
    }

    public void OnTargetItemSelected(string? selectedPath)
    {
        if (IsScanning || _suppressPathAutoRestore || string.IsNullOrWhiteSpace(selectedPath))
        {
            return;
        }

        if (_cache.TryGet(selectedPath, out var cached))
        {
            if (!ReferenceEquals(_lastResult, cached))
            {
                RestoreCachedResult(cached);
            }
        }
        else
        {
            ClearDisplayedResultForPath(selectedPath);
        }
    }

    private bool CanStartAnalysis() => !IsScanning && !string.IsNullOrWhiteSpace(TargetPath);

    partial void OnTargetPathChanged(string value)
    {
        StartAnalysisCommand.NotifyCanExecuteChanged();

        if (IsScanning || _suppressPathAutoRestore || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (_cache.TryGet(value, out var cached) && !ReferenceEquals(_lastResult, cached))
        {
            RestoreCachedResult(cached);
        }
    }

    private bool CanClearAllCaches() => CachedEntryCount > 0;

    [RelayCommand(CanExecute = nameof(CanClearAllCaches))]
    public void ClearAllCaches()
    {
        _cache.Clear();
        CachedEntryCount = 0;
        IsShowingCachedResult = false;
        IsCurrentResultCached = false;
        RebuildTargetItems();
    }

    [RelayCommand(CanExecute = nameof(CanStartAnalysis))]
    private async Task StartAnalysisAsync()
    {
        var loc = LocalizationService.Instance;
        var path = TargetPath.Trim();
        if (!Directory.Exists(LongPathHelper.ToSafeIoPath(path)))
        {
            _dialogService.ShowWarning(loc.Get("Disk.Dialog.PathNotFoundTitle"), loc.Format("Disk.Dialog.PathNotFoundBody", path));
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        IsScanning = true;
        HasResult = false;
        TreeRows.Clear();
        DetailItems.Clear();

        var settings = _getSettings();
        RememberPath(path);

        _onStatusUpdated(new ScanProgress(loc.Get("Main.Status.Analyzing"), 0, 0, 0, path, 0, TimeSpan.Zero), true);
        using var throttle = new ScanProgressThrottle(p => _onStatusUpdated(p, true), intervalMs: 150);

        try
        {
            _logger.LogInformation("Starting disk analysis for {Path}", path);
            var options = new DiskAnalysisOptions
            {
                ExcludePatterns = settings.ExcludePatterns,
                ExcludeHiddenAndSystem = false,
                AppSettings = settings
            };

            var result = await _analyzer.AnalyzeAsync(path, options, throttle, _cts.Token);
            throttle.Stop();
            _lastResult = result;
            HasResult = true;

            bool isCached = _cache.UpdateAfterScan(path, result, settings.DiskAnalysisCacheThresholdSeconds);
            CachedEntryCount = _cache.Count;
            IsShowingCachedResult = false;
            IsCurrentResultCached = isCached;
            RebuildTargetItems();

            ApplyResultToUi(result);
            _onIssuesUpdated(result.Issues);
            _onStatusUpdated(new ScanProgress(
                result.WasCancelled
                    ? loc.Get("Main.Status.Cancelled")
                    : result.AbortedByNetworkFailure
                        ? loc.Get("Main.Status.NetworkAborted")
                        : loc.Get("Main.Status.Completed"),
                result.ScannedFileCount,
                result.ScannedDirectoryCount,
                result.ScannedBytes,
                result.RootNode.GetFullPath(),
                result.Issues.Count,
                result.Elapsed), false);

            if (result.AbortedByNetworkFailure)
            {
                _dialogService.ShowWarning(loc.Get("Disk.Dialog.NetworkAbortTitle"), loc.Get("Disk.Dialog.NetworkAbortBody"));
            }
        }
        catch (Exception ex)
        {
            throttle.Stop();
            _onStatusUpdated(new ScanProgress(loc.Get("Main.Status.Error"), 0, 0, 0, path, 0, TimeSpan.Zero), false);
            _logger.LogError(ex, "Disk analysis failed for {Path}", path);
            _dialogService.ShowError(loc.Get("Disk.Dialog.ErrorTitle"), loc.Format("Disk.Dialog.ErrorBody", ex.Message));
        }
        finally
        {
            throttle.Stop();
            IsScanning = false;
        }
    }

    private bool CanCancelAnalysis() => IsScanning;

    [RelayCommand(CanExecute = nameof(CanCancelAnalysis))]
    private void CancelAnalysis()
    {
        _cts?.Cancel();
    }

    private bool CanExportCsv() => !IsScanning && HasResult && _lastResult is not null;

    [RelayCommand(CanExecute = nameof(CanExportCsv))]
    private async Task ExportCsvAsync()
    {
        if (_lastResult is null)
        {
            return;
        }

        var filePath = _dialogService.SaveCsvFile($"disk-analysis-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            await CsvExporter.ExportDiskAnalysisAsync(_lastResult, filePath);
            _dialogService.ShowInfo(
                LocalizationService.Instance.Get("Disk.Dialog.CsvDoneTitle"),
                LocalizationService.Instance.Format("Disk.Dialog.CsvDoneBody", filePath));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CSV export failed");
            _dialogService.ShowError(LocalizationService.Instance.Get("Disk.Dialog.CsvErrorTitle"), ex.Message);
        }
    }

    [RelayCommand]
    private void ToggleExpand(DirectoryTreeRowViewModel? row)
    {
        if (row is null || !row.HasChildren)
        {
            return;
        }

        int index = TreeRows.IndexOf(row);
        if (index < 0)
        {
            return;
        }

        if (row.IsExpanded)
        {
            // Collapse: remove all descendants with depth > row.Depth
            row.IsExpanded = false;
            int removeIdx = index + 1;
            while (removeIdx < TreeRows.Count && TreeRows[removeIdx].Depth > row.Depth)
            {
                TreeRows.RemoveAt(removeIdx);
            }
        }
        else
        {
            // Expand: insert direct children sorted by TotalSize desc
            row.IsExpanded = true;
            int insertIdx = index + 1;
            foreach (var child in row.Node.Subdirectories)
            {
                TreeRows.Insert(insertIdx++, new DirectoryTreeRowViewModel(child, row.Depth + 1, row.RootTotalSize));
            }
        }
    }

    public void DrillIntoDirectory(FolderDetailItemViewModel? item)
    {
        if (item is null || !item.IsDirectory || item.DirectoryNode is null)
        {
            return;
        }

        // Ensure parent chain is expanded in TreeRows and select target node
        var targetNode = item.DirectoryNode;
        var existing = TreeRows.FirstOrDefault(r => ReferenceEquals(r.Node, targetNode));
        if (existing is null && SelectedTreeRow is not null && !SelectedTreeRow.IsExpanded)
        {
            ToggleExpand(SelectedTreeRow);
            existing = TreeRows.FirstOrDefault(r => ReferenceEquals(r.Node, targetNode));
        }

        if (existing is not null)
        {
            SelectedTreeRow = existing;
        }
        else
        {
            LoadDetailItemsForNode(targetNode);
        }
    }

    [RelayCommand]
    private void OpenInExplorer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            SafeFileOperator.OpenInExplorer(path, selectItem: File.Exists(LongPathHelper.ToSafeIoPath(path)));
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(LocalizationService.Instance.Get("Disk.Dialog.ExplorerErrorTitle"), ex.Message);
        }
    }

    [RelayCommand]
    private void CopyPath(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            _clipboardService.SetText(path);
        }
    }

    [RelayCommand]
    private void AddFolderToDuplicateFinder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var folder = Directory.Exists(LongPathHelper.ToSafeIoPath(path))
            ? path
            : Path.GetDirectoryName(path);

        if (!string.IsNullOrWhiteSpace(folder))
        {
            _onAddToDuplicateFinder(folder);
        }
    }

    [RelayCommand]
    private async Task RecycleDetailItemAsync(FolderDetailItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        if (item.IsNetwork)
        {
            _dialogService.ShowWarning(loc.Get("Disk.Dialog.CannotDeleteTitle"), loc.Get("Disk.Dialog.CannotDeleteNetworkBody"));
            return;
        }

        var confirmItem = new RecycleConfirmItem(item.Name, item.FullPath, item.SizeBytes, item.IsDirectory);
        if (!_dialogService.ShowRecycleConfirmDialog([confirmItem], []))
        {
            return;
        }

        var request = new RecycleFileRequest(
            FullPath: item.FullPath,
            ExpectedSize: item.IsDirectory ? null : item.SizeBytes,
            ExpectedLastWriteTimeUtc: item.IsDirectory ? null : item.LastWriteTimeUtc,
            IsDirectory: item.IsDirectory);

        var batch = await _safeFileOperator.MoveToRecycleBinAsync([request]);
        var res = batch.Items.FirstOrDefault();
        if (res is null)
        {
            return;
        }

        if (res.Status == RecycleItemStatus.Recycled)
        {
            DetailItems.Remove(item);
            if (SelectedTreeRow is not null && item.IsDirectory && item.DirectoryNode is not null)
            {
                SelectedTreeRow.Node.Subdirectories.Remove(item.DirectoryNode);
                var rowToRemove = TreeRows.FirstOrDefault(r => ReferenceEquals(r.Node, item.DirectoryNode));
                if (rowToRemove is not null)
                {
                    if (rowToRemove.IsExpanded)
                    {
                        ToggleExpand(rowToRemove);
                    }
                    TreeRows.Remove(rowToRemove);
                }
            }
            _dialogService.ShowInfo(loc.Get("Disk.Dialog.RecycledTitle"), loc.Format("Disk.Dialog.RecycledBody", item.Name));
        }
        else
        {
            _dialogService.ShowWarning(loc.Get("Disk.Dialog.RecycleFailedTitle"), res.Message);
        }
    }

    private void RestoreCachedResult(DiskAnalysisResult cached)
    {
        _lastResult = cached;
        HasResult = true;
        IsShowingCachedResult = true;
        IsCurrentResultCached = true;
        ApplyResultToUi(cached);
        _onIssuesUpdated(cached.Issues);
        _onStatusUpdated(new ScanProgress(
            LocalizationService.Instance.Get("Main.Status.CacheRestored"),
            cached.ScannedFileCount,
            cached.ScannedDirectoryCount,
            cached.ScannedBytes,
            cached.RootNode.GetFullPath(),
            cached.Issues.Count,
            cached.Elapsed), false);
    }

    private void ClearDisplayedResult(DriveSummary? previewSummary)
    {
        _lastResult = null;
        HasResult = false;
        IsShowingCachedResult = false;
        IsCurrentResultCached = false;
        LastScanText = "-";
        TreeRows.Clear();
        DetailItems.Clear();
        SelectedTreeRow = null;
        SelectedFolderHeader = LocalizationService.Instance.Get("Disk.SelectFolderPrompt");

        if (previewSummary is not null)
        {
            UpdateDriveSummaryPreview(previewSummary);
        }
        else
        {
            SummaryTotalText = "-";
            SummaryUsedText = "-";
            SummaryFreeText = "-";
            SummaryFreePercentText = "-";
            SummaryScannedText = "-";
            SummaryUnmeasuredText = "-";
            SummaryUsedPercent = 0;
            SummaryScannedPercent = 0;
            SummaryStorageBadge = string.Empty;
        }

        _onIssuesUpdated([]);
        _onStatusUpdated(new ScanProgress(LocalizationService.Instance.Get("Main.Status.Idle"), 0, 0, 0, TargetPath, 0, TimeSpan.Zero), false);
    }

    private void ClearDisplayedResultForPath(string path)
    {
        DriveSummary? matchedDrive = null;
        try
        {
            var normalized = LongPathHelper.NormalizeDirectoryPath(path);
            matchedDrive = _detectedDrives
                .FirstOrDefault(d => string.Equals(d.Path, normalized, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // Ignore malformed path strings.
        }

        ClearDisplayedResult(matchedDrive);
    }

    private void UpdateDriveSummaryPreview(DriveSummary summary)
    {
        SummaryTotalText = ByteSizeFormatter.Format(summary.TotalBytes);
        SummaryUsedText = ByteSizeFormatter.Format(summary.UsedBytes);
        SummaryFreeText = ByteSizeFormatter.Format(summary.FreeBytes);
        SummaryFreePercentText = $"{summary.FreeRatio * 100.0:F1}%";
        SummaryUsedPercent = summary.UsedRatio * 100.0;
        SummaryScannedText = "-";
        SummaryUnmeasuredText = "-";
        SummaryScannedPercent = 0;
        SummaryStorageBadge = summary.StorageType switch
        {
            StorageType.LocalSsd => "Local SSD",
            StorageType.LocalHdd => "Local HDD",
            StorageType.NetworkSmb => "Network SMB",
            StorageType.Removable => "Removable",
            _ => "Storage"
        };
    }

    private void ApplyResultToUi(DiskAnalysisResult result)
    {
        var summary = result.DriveSummary;
        SummaryTotalText = summary.TotalBytes > 0 ? ByteSizeFormatter.Format(summary.TotalBytes) : "-";
        SummaryUsedText = summary.TotalBytes > 0 ? ByteSizeFormatter.Format(summary.UsedBytes) : "-";
        SummaryFreeText = summary.TotalBytes > 0 ? ByteSizeFormatter.Format(summary.FreeBytes) : "-";
        SummaryFreePercentText = summary.TotalBytes > 0 ? $"{summary.FreeRatio * 100.0:F1}%" : "-";
        SummaryUsedPercent = summary.UsedRatio * 100.0;
        SummaryScannedText = ByteSizeFormatter.Format(result.ScannedBytes);
        SummaryUnmeasuredText = result.IsDriveRootScan
            ? ByteSizeFormatter.Format(result.UnmeasuredOrSystemBytes)
            : LocalizationService.Instance.Get("Disk.Summary.SubfolderScope");
        SummaryScannedPercent = summary.TotalBytes > 0
            ? Math.Clamp((double)result.ScannedBytes / summary.TotalBytes, 0.0, 1.0) * 100.0
            : 100.0;
        SummaryStorageBadge = summary.StorageType switch
        {
            StorageType.LocalSsd => "Local SSD",
            StorageType.LocalHdd => "Local HDD",
            StorageType.NetworkSmb => "Network SMB",
            StorageType.Removable => "Removable",
            _ => "Storage"
        };
        LastScanText = result.ScannedAtUtc == default
            ? "-"
            : result.ScannedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

        TreeRows.Clear();
        long rootTotal = result.RootNode.TotalSize;
        var rootRow = new DirectoryTreeRowViewModel(result.RootNode, depth: 0, rootTotalSize: rootTotal, isExpanded: true);
        TreeRows.Add(rootRow);

        foreach (var child in result.RootNode.Subdirectories)
        {
            TreeRows.Add(new DirectoryTreeRowViewModel(child, depth: 1, rootTotalSize: rootTotal, isExpanded: false));
        }

        SelectedTreeRow = rootRow;
    }

    private void LoadDetailItemsForNode(DirectoryNode? node)
    {
        DetailItems.Clear();
        if (node is null)
        {
            SelectedFolderHeader = LocalizationService.Instance.Get("Disk.SelectFolderPrompt");
            return;
        }

        var fullPath = node.GetFullPath();
        SelectedFolderHeader = LocalizationService.Instance.Format(
            "Disk.FolderHeaderFormat",
            fullPath,
            ByteSizeFormatter.Format(node.TotalSize),
            node.TotalFileCount.ToString("N0"));
        bool isNetwork = LongPathHelper.IsNetworkPath(fullPath);

        var settings = _getSettings();
        var files = DiskUsageAnalyzer.LoadDirectFilesOnDemand(node, settings.ExcludePatterns, false);

        long maxItemSize = 0;
        foreach (var sub in node.Subdirectories)
        {
            if (sub.TotalSize > maxItemSize)
            {
                maxItemSize = sub.TotalSize;
            }
        }
        foreach (var file in files)
        {
            if (file.Size > maxItemSize)
            {
                maxItemSize = file.Size;
            }
        }

        var items = new List<FolderDetailItemViewModel>(node.Subdirectories.Count + files.Count);
        foreach (var sub in node.Subdirectories)
        {
            items.Add(new FolderDetailItemViewModel(sub, node.TotalSize, maxItemSize, isNetwork));
        }

        foreach (var file in files)
        {
            items.Add(new FolderDetailItemViewModel(file, fullPath, node.TotalSize, maxItemSize, isNetwork));
        }

        items.Sort(static (a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
        foreach (var item in items)
        {
            DetailItems.Add(item);
        }
    }
}
