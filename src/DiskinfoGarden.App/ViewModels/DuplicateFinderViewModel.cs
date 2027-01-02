using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskinfoGarden.App.Services;
using DiskinfoGarden.Core.Duplicates;
using DiskinfoGarden.Core.Export;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Localization;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Operations;
using DiskinfoGarden.Core.Settings;
using Microsoft.Extensions.Logging;

namespace DiskinfoGarden.App.ViewModels;

public sealed partial class DuplicateTargetFolderRowViewModel : ObservableObject
{
    private readonly Action _onCheckedChanged;

    public string Path { get; }

    [ObservableProperty]
    private bool _isChecked;

    public DuplicateTargetFolderRowViewModel(string path, bool isChecked, Action onCheckedChanged)
    {
        Path = path;
        _isChecked = isChecked;
        _onCheckedChanged = onCheckedChanged;
    }

    partial void OnIsCheckedChanged(bool value) => _onCheckedChanged();
}

public sealed partial class DuplicateFileRowViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public DuplicateFileItem Item { get; }
    public int GroupId { get; }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            OnPropertyChanged(nameof(IsSelected));
            _onSelectionChanged();
        }
    }

    public void ForceSetSelected(bool value)
    {
        if (_isSelected != value)
        {
            _isSelected = value;
            OnPropertyChanged(nameof(IsSelected));
        }
    }

    public string FileName => Item.FileName;
    public string FullPath => Item.GetFullPath();
    public string FormattedSize => ByteSizeFormatter.Format(Item.Size);
    public string LastWriteText => Item.LastWriteTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string StorageTypeText => Item.StorageType switch
    {
        StorageType.LocalSsd => "SSD",
        StorageType.LocalHdd => "HDD",
        StorageType.NetworkSmb => LocalizationService.Instance.Get("Dup.Storage.SmbPermanent"),
        StorageType.Removable => "Removable",
        _ => "Unknown"
    };
    public bool IsNetwork => Item.IsNetwork;
    public bool CanCheckForRecycle => true;
    public bool IsHardLinkMember => Item.IsHardLinkMember;
    public bool IsSuspectedCorrupt => Item.IsSuspectedCorrupt;
    public bool IsZipFile => ZipIntegrityChecker.IsZipFilePath(FullPath);

    public string MatchStatusText
    {
        get
        {
            var loc = LocalizationService.Instance;
            if (Item.IsStale)
            {
                return loc.Get("Dup.Match.Stale");
            }

            string segSuffix = Item.TotalSegmentCount > 0
                ? $" ({Item.MatchedSegmentCount}/{Item.TotalSegmentCount})"
                : string.Empty;

            if (Item.IsSuspectedCorrupt)
            {
                return loc.Get("Dup.GroupStatus.Corrupt") + segSuffix;
            }

            return Item.MatchKind switch
            {
                DuplicateMatchKind.ExactMatch => loc.Get("Dup.Match.Exact"),
                DuplicateMatchKind.ProbableMatch => (string.IsNullOrEmpty(Item.SubGroupLabel)
                    ? loc.Get("Dup.Match.Probable")
                    : loc.Format("Dup.Match.ProbableWithSubFormat", Item.SubGroupLabel)) + segSuffix,
                _ => loc.Get("Dup.Match.Candidate") + segSuffix
            };
        }
    }

    public string WarningText
    {
        get
        {
            var loc = LocalizationService.Instance;
            var parts = new List<string>(2);
            if (Item.IsSuspectedCorrupt)
            {
                parts.Add(loc.Get("Dup.Warn.SuspectedCorrupt"));
            }
            if (Item.IsHardLinkMember)
            {
                parts.Add(loc.Format("Dup.Badge.HardLinkMemberFormat", Item.HardLinkGroupId));
            }
            return parts.Count == 0 ? string.Empty : string.Join(" / ", parts);
        }
    }

    public string HardLinkNotice => Item.IsHardLinkMember
        ? LocalizationService.Instance.Format("Dup.Badge.HardLinkMemberFormat", Item.HardLinkGroupId)
        : string.Empty;

    public string ZipIntegrityText
    {
        get
        {
            if (!IsZipFile && Item.ZipIntegrityStatus == ZipIntegrityStatus.NotChecked)
            {
                return string.Empty;
            }

            var loc = LocalizationService.Instance;
            return Item.ZipIntegrityStatus switch
            {
                ZipIntegrityStatus.NotChecked => loc.Get("Dup.Zip.NotChecked"),
                ZipIntegrityStatus.Valid => loc.Get("Dup.Zip.Valid"),
                ZipIntegrityStatus.Corrupted => loc.Get("Dup.Zip.Corrupted"),
                ZipIntegrityStatus.CannotInspect => loc.Get("Dup.Zip.CannotInspect"),
                ZipIntegrityStatus.Cancelled => loc.Get("Dup.Zip.Cancelled"),
                _ => string.Empty
            };
        }
    }

    public string ZipIntegrityTooltip => Item.ZipIntegrityDetail ?? string.Empty;

    public DuplicateFileRowViewModel(
        DuplicateFileItem item,
        int groupId,
        Action onSelectionChanged)
    {
        Item = item;
        GroupId = groupId;
        _onSelectionChanged = onSelectionChanged;
    }

    public void RefreshDisplay()
    {
        OnPropertyChanged(nameof(StorageTypeText));
        OnPropertyChanged(nameof(MatchStatusText));
        OnPropertyChanged(nameof(WarningText));
        OnPropertyChanged(nameof(HardLinkNotice));
        OnPropertyChanged(nameof(ZipIntegrityText));
        OnPropertyChanged(nameof(ZipIntegrityTooltip));
    }
}

public sealed partial class DuplicateGroupRowViewModel : ObservableObject
{
    public DuplicateGroup Group { get; }
    public ObservableCollection<DuplicateFileRowViewModel> Files { get; }

    public int GroupId => Group.GroupId;
    public string RepresentativeFileName => Group.RepresentativeFileName;
    public long FileSize => Group.FileSize;
    public string FormattedUnitSize => ByteSizeFormatter.Format(Group.FileSize);
    public int DuplicateCount => Files.Count;
    public int DistinctPhysicalCount => Group.DistinctPhysicalCount;
    public long ReclaimableBytes => Group.ReclaimableBytes;
    public string FormattedReclaimable => ByteSizeFormatter.Format(Group.ReclaimableBytes);
    public string ShortSha256 => Group.ShortSha256;
    public bool HasHardLinks => Group.HasHardLinks;
    public bool HasProbableMatches => Group.HasProbableMatches;
    public bool HasSuspectedCorruption => Group.HasSuspectedCorruption;
    public bool IsQuickCheck => Group.IsQuickCheck;

    public string ComparisonStatusText
    {
        get
        {
            var loc = LocalizationService.Instance;
            if (!Group.IsQuickCheck)
            {
                return loc.Get("Dup.GroupStatus.Exact");
            }

            string segSuffix = Group.TotalSegmentCount > 0
                ? Group.MinMatchedSegmentCount == Group.MaxMatchedSegmentCount
                    ? $" ({Group.MaxMatchedSegmentCount}/{Group.TotalSegmentCount})"
                    : $" ({Group.MinMatchedSegmentCount}-{Group.MaxMatchedSegmentCount}/{Group.TotalSegmentCount})"
                : string.Empty;

            if (Group.HasProbableMatches && Group.HasSuspectedCorruption)
            {
                return $"{loc.Get("Dup.GroupStatus.Probable")} / {loc.Get("Dup.GroupStatus.Corrupt")}{segSuffix}";
            }
            if (Group.HasProbableMatches)
            {
                return loc.Get("Dup.GroupStatus.Probable") + segSuffix;
            }
            return loc.Get("Dup.GroupStatus.Corrupt") + segSuffix;
        }
    }

    public string NotesBadge
    {
        get
        {
            var loc = LocalizationService.Instance;
            var parts = new List<string>(2);
            if (Group.HasSuspectedCorruption)
            {
                parts.Add(loc.Get("Dup.Badge.SuspectedCorruptGroup"));
            }
            if (Group.HasHardLinks)
            {
                parts.Add(loc.Get("Dup.Badge.HardLinkGroup"));
            }
            return parts.Count == 0 ? string.Empty : string.Join(" / ", parts);
        }
    }

    public int SelectedCount => Files.Count(static f => f.IsSelected);

    public DuplicateGroupRowViewModel(
        DuplicateGroup group,
        Action onAnySelectionChanged)
    {
        Group = group;
        Files = [];

        foreach (var file in group.Files)
        {
            var row = new DuplicateFileRowViewModel(
                file,
                group.GroupId,
                onSelectionChanged: () =>
                {
                    OnPropertyChanged(nameof(SelectedCount));
                    onAnySelectionChanged();
                });
            Files.Add(row);
        }
    }

    public void RefreshCounts()
    {
        OnPropertyChanged(nameof(DuplicateCount));
        OnPropertyChanged(nameof(SelectedCount));
    }

    public void RefreshDisplay()
    {
        OnPropertyChanged(nameof(ComparisonStatusText));
        OnPropertyChanged(nameof(NotesBadge));
        OnPropertyChanged(nameof(DuplicateCount));
        OnPropertyChanged(nameof(SelectedCount));
        foreach (var f in Files)
        {
            f.RefreshDisplay();
        }
    }
}

public sealed partial class DuplicateFinderViewModel : ObservableObject
{
    private readonly DuplicateDetectionPipeline _pipeline;
    private readonly SafeFileOperator _safeFileOperator;
    private readonly ZipIntegrityChecker _zipChecker = new();
    private readonly IDialogService _dialogService;
    private readonly IClipboardService _clipboardService;
    private readonly ILogger<DuplicateFinderViewModel> _logger;
    private readonly Func<AppSettings> _getSettings;
    private readonly Action<ScanProgress, bool> _onStatusUpdated;
    private readonly Action<IReadOnlyList<ScanIssue>> _onIssuesUpdated;
    private readonly Action? _onOpenSettings;
    private readonly Action? _onSaveSettings;

    private CancellationTokenSource? _cts;
    private DuplicateDetectionResult? _lastResult;
    private bool _lastDetectSuspectedCorruption = true;

    public ObservableCollection<DuplicateTargetFolderRowViewModel> TargetFolders { get; } = [];
    public ObservableCollection<DuplicateGroupRowViewModel> Groups { get; } = [];

    [ObservableProperty]
    private IReadOnlyList<DuplicateGroupRowViewModel> _filteredGroups = [];

    private bool _filterShowExactMatch = true;
    public bool FilterShowExactMatch
    {
        get => _filterShowExactMatch;
        set
        {
            if (_filterShowExactMatch == value)
            {
                return;
            }

            if (!value && !_filterShowProbableMatch && !_filterShowSuspectedCorrupt)
            {
                ReassertToggleProperty(nameof(FilterShowExactMatch));
                return;
            }

            _filterShowExactMatch = value;
            OnPropertyChanged(nameof(FilterShowExactMatch));
            ApplyGroupFilter();
        }
    }

    private bool _filterShowProbableMatch = true;
    public bool FilterShowProbableMatch
    {
        get => _filterShowProbableMatch;
        set
        {
            if (_filterShowProbableMatch == value)
            {
                return;
            }

            if (!value && !_filterShowExactMatch && !_filterShowSuspectedCorrupt)
            {
                ReassertToggleProperty(nameof(FilterShowProbableMatch));
                return;
            }

            _filterShowProbableMatch = value;
            OnPropertyChanged(nameof(FilterShowProbableMatch));
            ApplyGroupFilter();
        }
    }

    private bool _filterShowSuspectedCorrupt = true;
    public bool FilterShowSuspectedCorrupt
    {
        get => _filterShowSuspectedCorrupt;
        set
        {
            if (_filterShowSuspectedCorrupt == value)
            {
                return;
            }

            if (!value && !_filterShowExactMatch && !_filterShowProbableMatch)
            {
                ReassertToggleProperty(nameof(FilterShowSuspectedCorrupt));
                return;
            }

            _filterShowSuspectedCorrupt = value;
            OnPropertyChanged(nameof(FilterShowSuspectedCorrupt));
            ApplyGroupFilter();
        }
    }

    [ObservableProperty]
    private string _groupsHeaderText = string.Empty;

    [ObservableProperty]
    private string _newFolderInput = string.Empty;

    [ObservableProperty]
    private DuplicateTargetFolderRowViewModel? _selectedTargetFolder;

    [ObservableProperty]
    private long _minSizeValue = 1;

    [ObservableProperty]
    private string _minSizeUnit = "KB";

    public IReadOnlyList<string> SizeUnits { get; } = ["B", "KB", "MB"];

    [ObservableProperty]
    private bool _excludeHiddenAndSystem = true;

    [ObservableProperty]
    private bool _excludeCloudPlaceholders = true;

    public bool ShowCloudDownloadWarning => !ExcludeCloudPlaceholders;

    [ObservableProperty]
    private bool _isHorizontalSplit;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartDetectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelDetectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    [NotifyCanExecuteChangedFor(nameof(RecycleCheckedFilesCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunFullCheckOnSelectedGroupCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckSelectedZipIntegrityCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckGroupZipsIntegrityCommand))]
    private bool _isScanning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    private bool _hasResult;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunFullCheckOnSelectedGroupCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckGroupZipsIntegrityCommand))]
    private DuplicateGroupRowViewModel? _selectedGroup;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckSelectedZipIntegrityCommand))]
    private DuplicateFileRowViewModel? _selectedFileRow;

    [ObservableProperty] private string _summaryGroupCountText = "0";
    [ObservableProperty] private string _summaryFileCountText = "0";
    [ObservableProperty] private string _summaryReclaimableText = "0 B";
    [ObservableProperty] private string _summaryReclaimableLabel = string.Empty;
    [ObservableProperty] private string _summaryCloudSkippedText = string.Empty;
    [ObservableProperty] private bool _hasSkippedCloudFiles;
    [ObservableProperty] private string _checkedSummaryText = string.Empty;
    [ObservableProperty] private string _guardNoticeText = string.Empty;
    [ObservableProperty] private string _bulkSelectFolderPrefix = string.Empty;
    [ObservableProperty] private string _unDupSettingsSummaryText = string.Empty;

    public DuplicateFinderViewModel(
        DuplicateDetectionPipeline pipeline,
        SafeFileOperator safeFileOperator,
        IDialogService dialogService,
        IClipboardService clipboardService,
        ILogger<DuplicateFinderViewModel> logger,
        Func<AppSettings> getSettings,
        Action<ScanProgress, bool> onStatusUpdated,
        Action<IReadOnlyList<ScanIssue>> onIssuesUpdated,
        Action? onOpenSettings = null,
        Action? onSaveSettings = null)
    {
        _pipeline = pipeline;
        _safeFileOperator = safeFileOperator;
        _dialogService = dialogService;
        _clipboardService = clipboardService;
        _logger = logger;
        _getSettings = getSettings;
        _onStatusUpdated = onStatusUpdated;
        _onIssuesUpdated = onIssuesUpdated;
        _onOpenSettings = onOpenSettings;
        _onSaveSettings = onSaveSettings;

        var s = getSettings();
        _excludeHiddenAndSystem = s.ExcludeHiddenAndSystem;
        _excludeCloudPlaceholders = s.ExcludeCloudPlaceholders;
        _isHorizontalSplit = s.DuplicateHorizontalSplit;
        _lastDetectSuspectedCorruption = s.DetectSuspectedCorruption;
        SetMinSizeFromBytes(s.MinDuplicateFileSizeBytes);

        foreach (var entry in s.DuplicateTargetFolders)
        {
            if (!string.IsNullOrWhiteSpace(entry.Path))
            {
                TargetFolders.Add(new DuplicateTargetFolderRowViewModel(entry.Path, entry.IsChecked, OnTargetSelectionChanged));
            }
        }

        RefreshSettingsSummary();
        UpdateSummaryReclaimableLabel();
        UpdateGroupsHeaderText();
        UpdateCheckedSummary();

        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RefreshSettingsSummary();
            UpdateSummaryReclaimableLabel();
            UpdateGroupsHeaderText();
            UpdateCheckedSummary();
            foreach (var g in Groups)
            {
                g.RefreshDisplay();
            }
            if (_lastResult is not null && _lastResult.SkippedCloudPlaceholderCount > 0)
            {
                SummaryCloudSkippedText = LocalizationService.Instance.Format(
                    "Dup.Summary.CloudSkippedFormat",
                    _lastResult.SkippedCloudPlaceholderCount.ToString("N0"));
            }
        };

        TargetFolders.CollectionChanged += (_, _) => StartDetectionCommand.NotifyCanExecuteChanged();
    }

    public void RefreshSettingsSummary()
    {
        var s = _getSettings();
        var loc = LocalizationService.Instance;
        UnDupSettingsSummaryText = s.FullCheckUnlimited
            ? loc.Get("Dup.UnDupSummary.Unlimited")
            : loc.Format(
                "Dup.UnDupSummary.ThresholdFormat",
                s.FullCheckThresholdMiB.ToString("N0"),
                s.QuickCheckSegmentSizeMiB.ToString("0.##"),
                s.QuickCheckSegmentCount.ToString("N0"));
    }

    private void UpdateSummaryReclaimableLabel()
    {
        var loc = LocalizationService.Instance;
        SummaryReclaimableLabel = Groups.Any(static g => g.IsQuickCheck)
            ? loc.Get("Dup.Summary.ReclaimableReference")
            : loc.Get("Dup.Summary.Reclaimable");
    }

    partial void OnExcludeCloudPlaceholdersChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCloudDownloadWarning));
    }

    private void SetMinSizeFromBytes(long bytes)
    {
        if (bytes >= 1024 * 1024 && bytes % (1024 * 1024) == 0)
        {
            MinSizeValue = bytes / (1024 * 1024);
            MinSizeUnit = "MB";
        }
        else if (bytes >= 1024 && bytes % 1024 == 0)
        {
            MinSizeValue = bytes / 1024;
            MinSizeUnit = "KB";
        }
        else
        {
            MinSizeValue = Math.Max(1, bytes);
            MinSizeUnit = "B";
        }
    }

    private long ComputeMinSizeBytes()
    {
        long multiplier = MinSizeUnit switch
        {
            "MB" => 1024L * 1024L,
            "KB" => 1024L,
            _ => 1L
        };
        return Math.Max(1, MinSizeValue * multiplier);
    }

    public void AddTargetFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return;
        }

        try
        {
            var normalized = LongPathHelper.NormalizeDirectoryPath(folderPath);
            var existing = TargetFolders.FirstOrDefault(p => string.Equals(p.Path, normalized, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.IsChecked = true;
            }
            else
            {
                TargetFolders.Add(new DuplicateTargetFolderRowViewModel(normalized, isChecked: true, OnTargetSelectionChanged));
                PersistTargetFolders();
                StartDetectionCommand.NotifyCanExecuteChanged();
            }
        }
        catch
        {
            // Ignore malformed drag-and-drop paths.
        }
    }

    private void OnTargetSelectionChanged()
    {
        PersistTargetFolders();
        StartDetectionCommand.NotifyCanExecuteChanged();
    }

    private void PersistTargetFolders()
    {
        var s = _getSettings();
        s.DuplicateTargetFolders = TargetFolders
            .Select(static t => new DuplicateTargetFolderEntry { Path = t.Path, IsChecked = t.IsChecked })
            .ToList();
        _onSaveSettings?.Invoke();
    }

    [RelayCommand]
    private void RemoveTargetFolder(DuplicateTargetFolderRowViewModel? target)
    {
        if (target is null)
        {
            return;
        }

        if (TargetFolders.Remove(target))
        {
            PersistTargetFolders();
            StartDetectionCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void OpenComparisonSettings()
    {
        _onOpenSettings?.Invoke();
        RefreshSettingsSummary();
    }

    [RelayCommand]
    private void BrowseAndAddFolder()
    {
        var folder = _dialogService.BrowseFolder(title: LocalizationService.Instance.Get("Dup.Dialog.AddFolderTitle"));
        if (!string.IsNullOrWhiteSpace(folder))
        {
            AddTargetFolder(folder);
        }
    }

    [RelayCommand]
    private void AddPathFromInput()
    {
        if (string.IsNullOrWhiteSpace(NewFolderInput))
        {
            return;
        }

        AddTargetFolder(NewFolderInput.Trim());
        NewFolderInput = string.Empty;
    }

    [RelayCommand]
    private void RemoveSelectedTarget()
    {
        if (SelectedTargetFolder is not null && TargetFolders.Remove(SelectedTargetFolder))
        {
            PersistTargetFolders();
            StartDetectionCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void ClearTargets()
    {
        if (TargetFolders.Count > 0)
        {
            TargetFolders.Clear();
            PersistTargetFolders();
            StartDetectionCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void ToggleSplitOrientation()
    {
        IsHorizontalSplit = !IsHorizontalSplit;
        _getSettings().DuplicateHorizontalSplit = IsHorizontalSplit;
    }

    private bool CanStartDetection() => !IsScanning && TargetFolders.Any(static t => t.IsChecked);

    [RelayCommand(CanExecute = nameof(CanStartDetection))]
    private async Task StartDetectionAsync()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        IsScanning = true;
        HasResult = false;
        GuardNoticeText = string.Empty;
        Groups.Clear();
        FilteredGroups = [];
        UpdateGroupsHeaderText();
        SelectedGroup = null;
        UpdateCheckedSummary();

        var settings = _getSettings();
        long minBytes = ComputeMinSizeBytes();
        settings.MinDuplicateFileSizeBytes = minBytes;
        settings.ExcludeHiddenAndSystem = ExcludeHiddenAndSystem;
        settings.ExcludeCloudPlaceholders = ExcludeCloudPlaceholders;

        // Snapshot UnDup settings at scan start
        _lastDetectSuspectedCorruption = settings.DetectSuspectedCorruption;
        long segmentBytes = Math.Max(4096L, (long)Math.Round(settings.QuickCheckSegmentSizeMiB * DuplicateDetectionOptions.BytesPerMiB));
        var options = new DuplicateDetectionOptions
        {
            MinFileSizeBytes = minBytes,
            ExcludeHiddenAndSystem = ExcludeHiddenAndSystem,
            ExcludeCloudPlaceholders = ExcludeCloudPlaceholders,
            ExcludePatterns = settings.ExcludePatterns.ToList(),
            AppSettings = settings.Clone(),
            FullCheckUnlimited = settings.FullCheckUnlimited,
            FullCheckThresholdBytes = settings.FullCheckThresholdMiB * DuplicateDetectionOptions.BytesPerMiB,
            QuickCheckSegmentSizeBytes = segmentBytes,
            QuickCheckSegmentCount = settings.QuickCheckSegmentCount,
            DetectSuspectedCorruption = settings.DetectSuspectedCorruption
        };

        var loc = LocalizationService.Instance;
        _onStatusUpdated(new ScanProgress(loc.Get("Dup.Stage.Metadata"), 0, 0, 0, string.Empty, 0, TimeSpan.Zero), true);
        using var throttle = new ScanProgressThrottle(p => _onStatusUpdated(p, true), intervalMs: 150);

        try
        {
            var activeTargets = TargetFolders.Where(static t => t.IsChecked).Select(static t => t.Path).ToList();
            _logger.LogInformation("Starting duplicate detection on {Count} checked folders (of {Total} registered)", activeTargets.Count, TargetFolders.Count);
            var result = await _pipeline.DetectAsync(activeTargets, options, throttle, _cts.Token);
            throttle.Stop();
            _lastResult = result;
            HasResult = true;

            ApplyResultToUi(result);
            _onIssuesUpdated(result.Issues);
            _onStatusUpdated(new ScanProgress(
                result.WasCancelled
                    ? loc.Get("Main.Status.Cancelled")
                    : result.AbortedByNetworkFailure
                        ? loc.Get("Main.Status.NetworkAborted")
                        : loc.Get("Main.Status.Completed"),
                result.ScannedFileCount,
                result.DirectoryTable.Count,
                result.TotalReclaimableBytes,
                string.Empty,
                result.Issues.Count,
                result.Elapsed), false);

            if (result.AbortedByNetworkFailure)
            {
                _dialogService.ShowWarning(loc.Get("Disk.Dialog.NetworkAbortTitle"), loc.Get("Dup.Dialog.NetworkAbortBody"));
            }
        }
        catch (Exception ex)
        {
            throttle.Stop();
            _onStatusUpdated(new ScanProgress(loc.Get("Main.Status.Error"), 0, 0, 0, string.Empty, 0, TimeSpan.Zero), false);
            _logger.LogError(ex, "Duplicate detection failed");
            _dialogService.ShowError(loc.Get("Dup.Dialog.ErrorTitle"), loc.Format("Dup.Dialog.ErrorBody", ex.Message));
        }
        finally
        {
            throttle.Stop();
            IsScanning = false;
        }
    }

    private bool CanCancelDetection() => IsScanning;

    [RelayCommand(CanExecute = nameof(CanCancelDetection))]
    private void CancelDetection() => _cts?.Cancel();

    private bool CanExportCsv() => !IsScanning && HasResult && _lastResult is not null;

    [RelayCommand(CanExecute = nameof(CanExportCsv))]
    private async Task ExportCsvAsync()
    {
        if (_lastResult is null)
        {
            return;
        }

        var filePath = _dialogService.SaveCsvFile($"duplicates-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            await CsvExporter.ExportDuplicatesAsync(_lastResult, filePath);
            _dialogService.ShowInfo(
                LocalizationService.Instance.Get("Disk.Dialog.CsvDoneTitle"),
                LocalizationService.Instance.Format("Dup.Dialog.CsvDoneBody", filePath));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Duplicate CSV export failed");
            _dialogService.ShowError(LocalizationService.Instance.Get("Disk.Dialog.CsvErrorTitle"), ex.Message);
        }
    }

    private bool CanRunFullCheckOnSelectedGroup() =>
        !IsScanning && SelectedGroup is { IsQuickCheck: true };

    [RelayCommand(CanExecute = nameof(CanRunFullCheckOnSelectedGroup))]
    private async Task RunFullCheckOnSelectedGroupAsync()
    {
        var targetGroup = SelectedGroup;
        if (targetGroup is null || !targetGroup.IsQuickCheck)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        if (!_dialogService.ShowConfirm(
            loc.Get("Dup.FullCheck.ConfirmTitle"),
            loc.Format("Dup.FullCheck.ConfirmBody", targetGroup.RepresentativeFileName, targetGroup.Files.Count.ToString("N0"))))
        {
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        IsScanning = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var settings = _getSettings().Clone();
        int startGroupId = Groups.Count > 0 ? Groups.Max(static g => g.GroupId) + 1 : 1;

        _onStatusUpdated(new ScanProgress(loc.Get("Dup.Stage.FullHash"), 0, 0, 0, targetGroup.RepresentativeFileName, 0, TimeSpan.Zero, 0, targetGroup.Files.Count), true);
        using var throttle = new ScanProgressThrottle(p => _onStatusUpdated(p, true), intervalMs: 150);

        try
        {
            var fcResult = await _pipeline.RunFullCheckOnGroupAsync(targetGroup.Group, startGroupId, settings, throttle, _cts.Token);
            throttle.Stop();

            if (fcResult.WasCancelled)
            {
                if (fcResult.StaleFilePaths.Count > 0)
                {
                    var staleSet = fcResult.StaleFilePaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var row in targetGroup.Files)
                    {
                        if (staleSet.Contains(row.FullPath))
                        {
                            row.Item.IsStale = true;
                            row.RefreshDisplay();
                        }
                    }
                }

                _onStatusUpdated(new ScanProgress(loc.Get("Main.Status.Cancelled"), targetGroup.Files.Count, 0, 0, string.Empty, fcResult.Issues.Count, sw.Elapsed), false);
                return;
            }

            // Replace ONLY the selected QuickCheck group with returned exact-match groups
            int nextGroupId = Groups.Count > 0 ? Groups.Max(static g => g.GroupId) + 1 : 1;
            var updatedModels = new List<DuplicateGroup>(Groups.Count + fcResult.ExactGroups.Count);
            var preservedSelections = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            foreach (var g in Groups)
            {
                if (ReferenceEquals(g, targetGroup))
                {
                    continue;
                }

                updatedModels.Add(g.Group);
                foreach (var f in g.Files)
                {
                    if (f.IsSelected)
                    {
                        preservedSelections[f.FullPath] = true;
                    }
                }
            }

            var newExactGroupIds = new HashSet<int>();
            foreach (var eg in fcResult.ExactGroups)
            {
                var renumbered = new DuplicateGroup(
                    groupId: nextGroupId++,
                    fileSize: eg.FileSize,
                    sha256Hex: eg.Sha256Hex,
                    files: eg.Files,
                    distinctPhysicalCount: eg.DistinctPhysicalCount,
                    hasHardLinks: eg.HasHardLinks,
                    comparisonMode: DuplicateComparisonMode.FullCheck);
                updatedModels.Add(renumbered);
                newExactGroupIds.Add(renumbered.GroupId);
            }

            DuplicateDetectionPipeline.SortDuplicateGroups(updatedModels);
            RebuildGroupsAndResult(updatedModels, preservedSelections);

            SelectedGroup = FilteredGroups.FirstOrDefault(g => newExactGroupIds.Contains(g.GroupId))
                ?? FilteredGroups.FirstOrDefault();

            _onStatusUpdated(new ScanProgress(
                loc.Get("Main.Status.Completed"),
                targetGroup.Files.Count,
                0,
                Groups.Sum(static g => g.ReclaimableBytes),
                string.Empty,
                fcResult.Issues.Count,
                sw.Elapsed), false);

            if (fcResult.ExactGroups.Count == 0)
            {
                _dialogService.ShowInfo(
                    loc.Get("Dup.FullCheck.DoneTitle"),
                    loc.Get("Dup.FullCheck.NoExactMatchesBody"));
            }
            else if (fcResult.StaleFilePaths.Count > 0)
            {
                _dialogService.ShowWarning(
                    loc.Get("Dup.FullCheck.DoneTitle"),
                    loc.Format("Dup.FullCheck.DoneWithStaleBody", fcResult.ExactGroups.Count.ToString("N0"), fcResult.StaleFilePaths.Count.ToString("N0")));
            }
        }
        catch (Exception ex)
        {
            throttle.Stop();
            _logger.LogError(ex, "Full check on selected group failed");
            _onStatusUpdated(new ScanProgress(loc.Get("Main.Status.Error"), 0, 0, 0, string.Empty, 0, sw.Elapsed), false);
            _dialogService.ShowError(loc.Get("Dup.Dialog.ErrorTitle"), ex.Message);
        }
        finally
        {
            throttle.Stop();
            IsScanning = false;
        }
    }

    private bool CanCheckSelectedZip() => !IsScanning && SelectedFileRow is { IsZipFile: true };

    [RelayCommand(CanExecute = nameof(CanCheckSelectedZip))]
    private async Task CheckSelectedZipIntegrityAsync()
    {
        if (SelectedFileRow is not { IsZipFile: true } row)
        {
            return;
        }

        await RunZipIntegrityChecksAsync([row]);
    }

    private bool CanCheckGroupZips() =>
        !IsScanning && SelectedGroup is not null && SelectedGroup.Files.Any(static f => f.IsZipFile);

    [RelayCommand(CanExecute = nameof(CanCheckGroupZips))]
    private async Task CheckGroupZipsIntegrityAsync()
    {
        if (SelectedGroup is null)
        {
            return;
        }

        var zipRows = SelectedGroup.Files.Where(static f => f.IsZipFile).ToList();
        if (zipRows.Count == 0)
        {
            return;
        }

        await RunZipIntegrityChecksAsync(zipRows);
    }

    private async Task RunZipIntegrityChecksAsync(IReadOnlyList<DuplicateFileRowViewModel> rows)
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        IsScanning = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var loc = LocalizationService.Instance;
        var token = _cts.Token;

        try
        {
            int total = rows.Count;
            for (int i = 0; i < total; i++)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                var row = rows[i];
                int index = i;
                var fileProgress = new Progress<double>(ratio =>
                {
                    double overall = (index + ratio) / total;
                    _onStatusUpdated(new ScanProgress(
                        loc.Get("Dup.Zip.StageChecking"),
                        index,
                        0,
                        row.Item.Size,
                        row.FileName,
                        0,
                        sw.Elapsed,
                        (long)(overall * 1000.0),
                        1000), true);
                });

                _onStatusUpdated(new ScanProgress(
                    loc.Get("Dup.Zip.StageChecking"),
                    index,
                    0,
                    row.Item.Size,
                    row.FileName,
                    0,
                    sw.Elapsed,
                    (long)((double)index / total * 1000.0),
                    1000), true);

                var res = await _zipChecker.CheckAsync(row.FullPath, fileProgress, token);
                row.Item.ZipIntegrityStatus = res.Status;
                row.Item.ZipIntegrityDetail = res.Message;
                row.RefreshDisplay();

                if (res.Status == ZipIntegrityStatus.Cancelled)
                {
                    break;
                }
            }

            _onStatusUpdated(new ScanProgress(
                token.IsCancellationRequested ? loc.Get("Main.Status.Cancelled") : loc.Get("Main.Status.Completed"),
                total,
                0,
                rows.Sum(static r => r.Item.Size),
                string.Empty,
                0,
                sw.Elapsed), false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ZIP integrity check failed");
            _onStatusUpdated(new ScanProgress(loc.Get("Main.Status.Error"), 0, 0, 0, string.Empty, 0, sw.Elapsed), false);
            _dialogService.ShowError(loc.Get("Dup.Dialog.ErrorTitle"), ex.Message);
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    private void SelectOlderKeepNewest()
    {
        int skippedQuickGroups = 0;
        foreach (var groupVm in Groups)
        {
            // Bulk selection helpers target FullCheck (ExactMatch) groups ONLY.
            if (groupVm.IsQuickCheck)
            {
                skippedQuickGroups++;
                continue;
            }

            foreach (var f in groupVm.Files)
            {
                f.ForceSetSelected(false);
            }

            var ordered = groupVm.Files
                .OrderByDescending(static f => f.Item.LastWriteTimeUtc)
                .ThenBy(static f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var selectedSet = new HashSet<DuplicateFileItem>();
            // Skip index 0 (newest) so it stays preserved; also avoid auto-selecting SMB permanent-delete items.
            for (int i = 1; i < ordered.Count; i++)
            {
                var candidate = ordered[i];
                if (candidate.IsNetwork)
                {
                    continue;
                }

                selectedSet.Add(candidate.Item);
                if (SafeFileOperator.CanSafelySelectForRemoval(groupVm.Group, selectedSet))
                {
                    candidate.ForceSetSelected(true);
                }
                else
                {
                    selectedSet.Remove(candidate.Item);
                }
            }

            groupVm.RefreshCounts();
        }

        UpdateCheckedSummary();
        if (skippedQuickGroups > 0 && string.IsNullOrEmpty(GuardNoticeText))
        {
            GuardNoticeText = LocalizationService.Instance.Format(
                "Dup.Guard.BulkSkippedQuickCheckFormat",
                skippedQuickGroups.ToString("N0"));
        }
    }

    [RelayCommand]
    private void SelectUnderFolderPrefix()
    {
        var loc = LocalizationService.Instance;
        var prefix = BulkSelectFolderPrefix.Trim();
        if (string.IsNullOrWhiteSpace(prefix))
        {
            var picked = _dialogService.BrowseFolder(title: loc.Get("Dup.Dialog.SelectFolderPrefixTitle"));
            if (string.IsNullOrWhiteSpace(picked))
            {
                return;
            }
            prefix = picked;
            BulkSelectFolderPrefix = prefix;
        }

        string normalizedPrefix;
        try
        {
            normalizedPrefix = LongPathHelper.NormalizeDirectoryPath(prefix);
        }
        catch
        {
            _dialogService.ShowWarning(loc.Get("Dup.Dialog.InvalidPathTitle"), loc.Get("Dup.Dialog.InvalidPathBody"));
            return;
        }

        int skippedQuickGroups = 0;
        foreach (var groupVm in Groups)
        {
            // Bulk selection helpers target FullCheck (ExactMatch) groups ONLY.
            if (groupVm.IsQuickCheck)
            {
                skippedQuickGroups++;
                continue;
            }

            var selectedSet = groupVm.Files.Where(static f => f.IsSelected).Select(static f => f.Item).ToHashSet();

            foreach (var row in groupVm.Files)
            {
                if (row.IsSelected || row.IsNetwork)
                {
                    continue;
                }

                if (PathNormalizer.IsSameOrSubPath(normalizedPrefix, LongPathHelper.NormalizeDirectoryPath(row.Item.DirectoryPath)))
                {
                    selectedSet.Add(row.Item);
                    if (SafeFileOperator.CanSafelySelectForRemoval(groupVm.Group, selectedSet))
                    {
                        row.ForceSetSelected(true);
                    }
                    else
                    {
                        selectedSet.Remove(row.Item);
                    }
                }
            }

            groupVm.RefreshCounts();
        }

        UpdateCheckedSummary();
        if (skippedQuickGroups > 0 && string.IsNullOrEmpty(GuardNoticeText))
        {
            GuardNoticeText = loc.Format("Dup.Guard.BulkSkippedQuickCheckFormat", skippedQuickGroups.ToString("N0"));
        }
    }

    [RelayCommand]
    private void ClearAllSelections()
    {
        GuardNoticeText = string.Empty;
        foreach (var groupVm in Groups)
        {
            foreach (var f in groupVm.Files)
            {
                f.ForceSetSelected(false);
            }
            groupVm.RefreshCounts();
        }
        UpdateCheckedSummary();
    }

    private bool CanRecycleChecked() => !IsScanning && Groups.Any(static g => g.Files.Any(static f => f.IsSelected));

    [RelayCommand(CanExecute = nameof(CanRecycleChecked))]
    private async Task RecycleCheckedFilesAsync()
    {
        var checkedRows = Groups.SelectMany(static g => g.Files).Where(static f => f.IsSelected).ToList();
        if (checkedRows.Count == 0)
        {
            return;
        }

        var groupModels = Groups.Select(static g => g.Group).ToList();
        var selectionMap = new Dictionary<int, IReadOnlySet<DuplicateFileItem>>();
        var rowByPath = new Dictionary<string, DuplicateFileRowViewModel>(StringComparer.OrdinalIgnoreCase);

        foreach (var g in Groups)
        {
            var sel = g.Files.Where(static f => f.IsSelected).Select(static f => f.Item).ToHashSet();
            if (sel.Count > 0)
            {
                selectionMap[g.GroupId] = sel;
                foreach (var row in g.Files.Where(static f => f.IsSelected))
                {
                    rowByPath[row.FullPath] = row;
                }
            }
        }

        var safetyReport = SafeFileOperator.AnalyzeDeletionSafety(groupModels, selectionMap);
        var confirmItems = checkedRows
            .Select(static r => new RecycleConfirmItem(r.FileName, r.FullPath, r.Item.Size, IsDirectory: false, IsPermanentDelete: r.IsNetwork))
            .ToList();

        if (!_dialogService.ShowRecycleConfirmDialog(confirmItems, [], safetyReport, isPermanentDeleteOnly: false))
        {
            return;
        }

        var batchResult = await _safeFileOperator.MoveDuplicatesToRecycleBinAsync(
            groupModels,
            selectionMap,
            allowDeleteAllInGroupWithWarning: true,
            allowPermanentDeleteForNetwork: true);

        var allResults = batchResult.Items.ToList();

        // Explicit permanent-delete fallback prompt ONLY for items where Recycle Bin was unavailable
        // (e.g., file exceeds Recycle Bin limit or Recycle Bin disabled on that drive).
        var unavailableItems = allResults
            .Where(static r => r.Status == RecycleItemStatus.RecycleBinUnavailable)
            .ToList();

        if (unavailableItems.Count > 0)
        {
            var fallbackConfirmItems = new List<RecycleConfirmItem>(unavailableItems.Count);
            var fallbackRequests = new List<RecycleFileRequest>(unavailableItems.Count);

            foreach (var u in unavailableItems)
            {
                if (rowByPath.TryGetValue(u.FullPath, out var row))
                {
                    fallbackConfirmItems.Add(new RecycleConfirmItem(
                        row.FileName,
                        row.FullPath,
                        row.Item.Size,
                        IsDirectory: false,
                        IsPermanentDelete: true));
                    fallbackRequests.Add(new RecycleFileRequest(
                        FullPath: row.FullPath,
                        ExpectedSize: row.Item.Size,
                        ExpectedLastWriteTimeUtc: row.Item.LastWriteTimeUtc,
                        DuplicateGroupId: row.GroupId,
                        IsDirectory: false,
                        ExpectedPhysicalId: row.Item.PhysicalId,
                        AllowPermanentDelete: true));
                }
            }

            if (fallbackConfirmItems.Count > 0 &&
                _dialogService.ShowRecycleConfirmDialog(fallbackConfirmItems, [], safetyReport: null, isPermanentDeleteOnly: true))
            {
                var permResult = await _safeFileOperator.MoveToRecycleBinAsync(fallbackRequests);
                var permByPath = permResult.Items.ToDictionary(static r => r.FullPath, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < allResults.Count; i++)
                {
                    if (allResults[i].Status == RecycleItemStatus.RecycleBinUnavailable &&
                        permByPath.TryGetValue(allResults[i].FullPath, out var updated))
                    {
                        allResults[i] = updated;
                    }
                }
            }
        }

        var deletedPaths = allResults
            .Where(static r => r.Status is RecycleItemStatus.Recycled or RecycleItemStatus.PermanentlyDeleted)
            .Select(static r => r.FullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (deletedPaths.Count > 0)
        {
            int? previousSelectedGroupId = SelectedGroup?.GroupId;
            int nextGroupId = Groups.Count > 0 ? Groups.Max(static g => g.GroupId) + 1 : 1;
            var preservedSelections = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var updatedModels = new List<DuplicateGroup>(Groups.Count);

            foreach (var groupVm in Groups)
            {
                foreach (var f in groupVm.Files)
                {
                    if (f.IsSelected && !deletedPaths.Contains(f.FullPath))
                    {
                        preservedSelections[f.FullPath] = true;
                    }
                }

                bool affected = groupVm.Files.Any(f => deletedPaths.Contains(f.FullPath));
                if (!affected)
                {
                    updatedModels.Add(groupVm.Group);
                    continue;
                }

                var reevaluatedGroups = DuplicateGroup.ReevaluateAfterRemoval(
                    groupVm.Group,
                    deletedPaths,
                    _lastDetectSuspectedCorruption,
                    ref nextGroupId);

                foreach (var rg in reevaluatedGroups)
                {
                    updatedModels.Add(rg);
                }
            }

            DuplicateDetectionPipeline.SortDuplicateGroups(updatedModels);
            RebuildGroupsAndResult(updatedModels, preservedSelections);
            SelectedGroup = FilteredGroups.FirstOrDefault(g => g.GroupId == previousSelectedGroupId)
                ?? FilteredGroups.FirstOrDefault();
        }

        var loc = LocalizationService.Instance;
        int succeededCount = deletedPaths.Count;
        var failed = allResults
            .Where(static r => r.Status is not (RecycleItemStatus.Recycled or RecycleItemStatus.PermanentlyDeleted))
            .ToList();

        if (failed.Count == 0)
        {
            _dialogService.ShowInfo(
                loc.Get("Dup.Dialog.RecycledTitle"),
                loc.Format("Dup.Dialog.RecycledBody", succeededCount.ToString("N0")));
        }
        else
        {
            var detail = string.Join(Environment.NewLine, failed.Take(10).Select(static f => $"・{Path.GetFileName(f.FullPath)}: {f.Message}"));
            _dialogService.ShowWarning(
                loc.Get("Dup.Dialog.PartialRecycleTitle"),
                loc.Format("Dup.Dialog.PartialRecycleBody", succeededCount.ToString("N0"), failed.Count.ToString("N0"), detail));
        }
    }

    [RelayCommand]
    private void OpenFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var loc = LocalizationService.Instance;
        if (SafeFileOperator.IsExecutableOrScriptFile(path))
        {
            if (!_dialogService.ShowConfirm(
                loc.Get("Dup.OpenExec.Title"),
                loc.Format("Dup.OpenExec.Body", Path.GetFileName(path), path),
                isWarning: true))
            {
                return;
            }
        }

        try
        {
            SafeFileOperator.OpenFileWithDefaultApp(path);
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(loc.Get("Dup.OpenFileErrorTitle"), ex.Message);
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
            SafeFileOperator.OpenInExplorer(path, selectItem: true);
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

    private void RebuildGroupsAndResult(
        IReadOnlyList<DuplicateGroup> updatedModels,
        IReadOnlyDictionary<string, bool> preservedSelections)
    {
        Groups.Clear();
        foreach (var g in updatedModels)
        {
            var gvm = new DuplicateGroupRowViewModel(g, onAnySelectionChanged: UpdateCheckedSummary);
            foreach (var f in gvm.Files)
            {
                if (preservedSelections.ContainsKey(f.FullPath))
                {
                    f.ForceSetSelected(true);
                }
            }
            gvm.RefreshCounts();
            Groups.Add(gvm);
        }

        if (_lastResult is not null)
        {
            _lastResult = _lastResult with
            {
                Groups = updatedModels,
                TotalDuplicateFiles = updatedModels.Sum(static g => (long)g.Files.Count),
                TotalReclaimableBytes = updatedModels.Sum(static g => g.ReclaimableBytes)
            };
        }

        UpdateSummaryCountersFromCurrentGroups();
        UpdateSummaryReclaimableLabel();
        ApplyGroupFilter();
        UpdateCheckedSummary();
    }

    private void ApplyResultToUi(DuplicateDetectionResult result)
    {
        Groups.Clear();
        foreach (var g in result.Groups)
        {
            Groups.Add(new DuplicateGroupRowViewModel(g, onAnySelectionChanged: UpdateCheckedSummary));
        }

        SummaryGroupCountText = $"{result.Groups.Count:N0}";
        SummaryFileCountText = $"{result.TotalDuplicateFiles:N0}";
        SummaryReclaimableText = ByteSizeFormatter.Format(result.TotalReclaimableBytes);
        UpdateSummaryReclaimableLabel();

        HasSkippedCloudFiles = result.SkippedCloudPlaceholderCount > 0;
        SummaryCloudSkippedText = HasSkippedCloudFiles
            ? LocalizationService.Instance.Format("Dup.Summary.CloudSkippedFormat", result.SkippedCloudPlaceholderCount.ToString("N0"))
            : string.Empty;

        ApplyGroupFilter();
        SelectedGroup = FilteredGroups.FirstOrDefault();
        UpdateCheckedSummary();
    }

    private void ReassertToggleProperty(string propertyName)
    {
        OnPropertyChanged(propertyName);
        var syncContext = SynchronizationContext.Current;
        if (syncContext is not null)
        {
            syncContext.Post(_ => OnPropertyChanged(propertyName), null);
        }
    }

    private bool MatchesGroupFilter(DuplicateGroupRowViewModel groupVm)
    {
        if (!groupVm.IsQuickCheck)
        {
            return _filterShowExactMatch;
        }

        // Mixed groups (both ProbableMatch and SuspectedCorruption) match EITHER filter!
        return (_filterShowProbableMatch && groupVm.HasProbableMatches) ||
               (_filterShowSuspectedCorrupt && groupVm.HasSuspectedCorruption);
    }

    private void ApplyGroupFilter()
    {
        if (_filterShowExactMatch && _filterShowProbableMatch && _filterShowSuspectedCorrupt)
        {
            FilteredGroups = Groups.ToList();
        }
        else
        {
            FilteredGroups = Groups.Where(MatchesGroupFilter).ToList();
        }

        UpdateGroupsHeaderText();

        if (SelectedGroup is not null && !FilteredGroups.Contains(SelectedGroup))
        {
            SelectedGroup = FilteredGroups.FirstOrDefault();
        }
    }

    private void UpdateGroupsHeaderText()
    {
        var loc = LocalizationService.Instance;
        if (Groups.Count > 0 && FilteredGroups.Count != Groups.Count)
        {
            GroupsHeaderText = loc.Format(
                "Dup.GroupsHeaderFilteredFormat",
                FilteredGroups.Count.ToString("N0"),
                Groups.Count.ToString("N0"));
        }
        else
        {
            GroupsHeaderText = loc.Get("Dup.GroupsHeader");
        }
    }

    private void UpdateSummaryCountersFromCurrentGroups()
    {
        SummaryGroupCountText = $"{Groups.Count:N0}";
        SummaryFileCountText = $"{Groups.Sum(static g => g.Files.Count):N0}";
        long reclaim = Groups.Sum(static g => g.ReclaimableBytes);
        SummaryReclaimableText = ByteSizeFormatter.Format(reclaim);
    }

    private void UpdateCheckedSummary()
    {
        var selected = Groups.SelectMany(static g => g.Files).Where(static f => f.IsSelected).ToList();
        long bytes = selected.Sum(static f => f.Item.Size);
        var loc = LocalizationService.Instance;
        CheckedSummaryText = loc.Format("Dup.CheckedSummaryFormat", selected.Count.ToString("N0"), ByteSizeFormatter.Format(bytes));

        if (selected.Count == 0)
        {
            GuardNoticeText = string.Empty;
        }
        else
        {
            var groupModels = Groups.Select(static g => g.Group).ToList();
            var selMap = new Dictionary<int, IReadOnlySet<DuplicateFileItem>>();
            foreach (var g in Groups)
            {
                var set = g.Files.Where(static f => f.IsSelected).Select(static f => f.Item).ToHashSet();
                if (set.Count > 0)
                {
                    selMap[g.GroupId] = set;
                }
            }

            var report = SafeFileOperator.AnalyzeDeletionSafety(groupModels, selMap);
            if (report.FullGroupDeletionGroupCount > 0)
            {
                GuardNoticeText = loc.Format("Dup.Guard.LiveFullGroupWarning", report.FullGroupDeletionGroupCount.ToString("N0"));
            }
            else if (report.PermanentDeleteRequiredPaths.Count > 0)
            {
                GuardNoticeText = loc.Format("Dup.Guard.LivePermanentWarning", report.PermanentDeleteRequiredPaths.Count.ToString("N0"));
            }
            else if (report.UnverifiedRetentionFileCount > 0)
            {
                GuardNoticeText = loc.Format("Dup.Guard.LiveUnverifiedWarning", report.UnverifiedRetentionFileCount.ToString("N0"));
            }
            else
            {
                GuardNoticeText = string.Empty;
            }
        }

        RecycleCheckedFilesCommand.NotifyCanExecuteChanged();
        CheckSelectedZipIntegrityCommand.NotifyCanExecuteChanged();
        CheckGroupZipsIntegrityCommand.NotifyCanExecuteChanged();
    }
}
