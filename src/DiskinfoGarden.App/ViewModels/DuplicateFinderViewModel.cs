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

public sealed partial class DuplicateFileRowViewModel : ObservableObject
{
    private readonly Func<DuplicateFileRowViewModel, bool, bool> _canChangeSelection;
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

            if (value && !_canChangeSelection(this, true))
            {
                OnPropertyChanged(nameof(IsSelected));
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
        StorageType.NetworkSmb => LocalizationService.Instance.Get("Dup.Storage.SmbReadOnly"),
        StorageType.Removable => "Removable",
        _ => "Unknown"
    };
    public bool IsNetwork => Item.IsNetwork;
    public bool CanCheckForRecycle => !Item.IsNetwork;
    public bool IsHardLinkMember => Item.IsHardLinkMember;
    public string HardLinkNotice => Item.IsHardLinkMember
        ? LocalizationService.Instance.Format("Dup.Badge.HardLinkMemberFormat", Item.HardLinkGroupId)
        : string.Empty;

    public DuplicateFileRowViewModel(
        DuplicateFileItem item,
        int groupId,
        Func<DuplicateFileRowViewModel, bool, bool> canChangeSelection,
        Action onSelectionChanged)
    {
        Item = item;
        GroupId = groupId;
        _canChangeSelection = canChangeSelection;
        _onSelectionChanged = onSelectionChanged;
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
    public string HardLinkBadge => Group.HasHardLinks ? LocalizationService.Instance.Get("Dup.Badge.HardLinkGroup") : string.Empty;

    public int SelectedCount => Files.Count(static f => f.IsSelected);

    public DuplicateGroupRowViewModel(
        DuplicateGroup group,
        Action onAnySelectionChanged,
        Action<string> onGuardBlocked)
    {
        Group = group;
        Files = [];

        foreach (var file in group.Files)
        {
            var row = new DuplicateFileRowViewModel(
                file,
                group.GroupId,
                canChangeSelection: (candidate, newVal) =>
                {
                    if (!newVal)
                    {
                        return true;
                    }

                    if (candidate.IsNetwork)
                    {
                        onGuardBlocked(LocalizationService.Instance.Get("Dup.Guard.NetworkCannotSelect"));
                        return false;
                    }

                    var proposed = Files.Where(static f => f.IsSelected).Select(static f => f.Item).ToHashSet();
                    proposed.Add(candidate.Item);
                    if (!SafeFileOperator.CanSafelySelectForRemoval(Group, proposed))
                    {
                        onGuardBlocked(LocalizationService.Instance.Get("Dup.Guard.MustKeepOneCopy"));
                        return false;
                    }
                    return true;
                },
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
}

public sealed partial class DuplicateFinderViewModel : ObservableObject
{
    private readonly DuplicateDetectionPipeline _pipeline;
    private readonly SafeFileOperator _safeFileOperator;
    private readonly IDialogService _dialogService;
    private readonly IClipboardService _clipboardService;
    private readonly ILogger<DuplicateFinderViewModel> _logger;
    private readonly Func<AppSettings> _getSettings;
    private readonly Action<ScanProgress, bool> _onStatusUpdated;
    private readonly Action<IReadOnlyList<ScanIssue>> _onIssuesUpdated;

    private CancellationTokenSource? _cts;
    private DuplicateDetectionResult? _lastResult;

    public ObservableCollection<string> TargetFolders { get; } = [];
    public ObservableCollection<DuplicateGroupRowViewModel> Groups { get; } = [];

    [ObservableProperty]
    private string _newFolderInput = string.Empty;

    [ObservableProperty]
    private string? _selectedTargetFolder;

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
    private bool _isScanning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    private bool _hasResult;

    [ObservableProperty]
    private DuplicateGroupRowViewModel? _selectedGroup;

    [ObservableProperty]
    private DuplicateFileRowViewModel? _selectedFileRow;

    [ObservableProperty] private string _summaryGroupCountText = "0";
    [ObservableProperty] private string _summaryFileCountText = "0";
    [ObservableProperty] private string _summaryReclaimableText = "0 B";
    [ObservableProperty] private string _summaryCloudSkippedText = string.Empty;
    [ObservableProperty] private bool _hasSkippedCloudFiles;
    [ObservableProperty] private string _checkedSummaryText = string.Empty;
    [ObservableProperty] private string _guardNoticeText = string.Empty;
    [ObservableProperty] private string _bulkSelectFolderPrefix = string.Empty;

    public DuplicateFinderViewModel(
        DuplicateDetectionPipeline pipeline,
        SafeFileOperator safeFileOperator,
        IDialogService dialogService,
        IClipboardService clipboardService,
        ILogger<DuplicateFinderViewModel> logger,
        Func<AppSettings> getSettings,
        Action<ScanProgress, bool> onStatusUpdated,
        Action<IReadOnlyList<ScanIssue>> onIssuesUpdated)
    {
        _pipeline = pipeline;
        _safeFileOperator = safeFileOperator;
        _dialogService = dialogService;
        _clipboardService = clipboardService;
        _logger = logger;
        _getSettings = getSettings;
        _onStatusUpdated = onStatusUpdated;
        _onIssuesUpdated = onIssuesUpdated;

        var s = getSettings();
        _excludeHiddenAndSystem = s.ExcludeHiddenAndSystem;
        _excludeCloudPlaceholders = s.ExcludeCloudPlaceholders;
        _isHorizontalSplit = s.DuplicateHorizontalSplit;
        SetMinSizeFromBytes(s.MinDuplicateFileSizeBytes);
        UpdateCheckedSummary();

        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            UpdateCheckedSummary();
            if (_lastResult is not null && _lastResult.SkippedCloudPlaceholderCount > 0)
            {
                SummaryCloudSkippedText = LocalizationService.Instance.Format(
                    "Dup.Summary.CloudSkippedFormat",
                    _lastResult.SkippedCloudPlaceholderCount.ToString("N0"));
            }
        };

        TargetFolders.CollectionChanged += (_, _) => StartDetectionCommand.NotifyCanExecuteChanged();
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
            if (!TargetFolders.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                TargetFolders.Add(normalized);
            }
        }
        catch
        {
            // Ignore malformed drag-and-drop paths.
        }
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
        if (SelectedTargetFolder is not null)
        {
            TargetFolders.Remove(SelectedTargetFolder);
        }
    }

    [RelayCommand]
    private void ClearTargets()
    {
        TargetFolders.Clear();
    }

    [RelayCommand]
    private void ToggleSplitOrientation()
    {
        IsHorizontalSplit = !IsHorizontalSplit;
        _getSettings().DuplicateHorizontalSplit = IsHorizontalSplit;
    }

    private bool CanStartDetection() => !IsScanning && TargetFolders.Count > 0;

    [RelayCommand(CanExecute = nameof(CanStartDetection))]
    private async Task StartDetectionAsync()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        IsScanning = true;
        HasResult = false;
        GuardNoticeText = string.Empty;
        Groups.Clear();
        SelectedGroup = null;
        UpdateCheckedSummary();

        var settings = _getSettings();
        long minBytes = ComputeMinSizeBytes();
        settings.MinDuplicateFileSizeBytes = minBytes;
        settings.ExcludeHiddenAndSystem = ExcludeHiddenAndSystem;
        settings.ExcludeCloudPlaceholders = ExcludeCloudPlaceholders;

        var loc = LocalizationService.Instance;
        _onStatusUpdated(new ScanProgress(loc.Get("Dup.Stage.Metadata"), 0, 0, 0, string.Empty, 0, TimeSpan.Zero), true);
        using var throttle = new ScanProgressThrottle(p => _onStatusUpdated(p, true), intervalMs: 150);

        try
        {
            _logger.LogInformation("Starting duplicate detection on {Count} folders", TargetFolders.Count);
            var options = new DuplicateDetectionOptions
            {
                MinFileSizeBytes = minBytes,
                ExcludeHiddenAndSystem = ExcludeHiddenAndSystem,
                ExcludeCloudPlaceholders = ExcludeCloudPlaceholders,
                ExcludePatterns = settings.ExcludePatterns,
                AppSettings = settings
            };

            var result = await _pipeline.DetectAsync(TargetFolders.ToList(), options, throttle, _cts.Token);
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

    [RelayCommand]
    private void SelectOlderKeepNewest()
    {
        GuardNoticeText = string.Empty;
        foreach (var groupVm in Groups)
        {
            // Keep the newest file (prefer local or newest overall) unselected; select older local files while preserving >=1 physical copy.
            foreach (var f in groupVm.Files)
            {
                f.ForceSetSelected(false);
            }

            var ordered = groupVm.Files
                .OrderByDescending(static f => f.Item.LastWriteTimeUtc)
                .ThenBy(static f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var selectedSet = new HashSet<DuplicateFileItem>();
            // Skip index 0 (newest) so it always stays preserved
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

        GuardNoticeText = string.Empty;
        foreach (var groupVm in Groups)
        {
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

        var localItems = new List<RecycleConfirmItem>();
        var excludedNet = new List<string>();
        foreach (var row in checkedRows)
        {
            if (row.IsNetwork)
            {
                excludedNet.Add(row.FullPath);
            }
            else
            {
                localItems.Add(new RecycleConfirmItem(row.FileName, row.FullPath, row.Item.Size));
            }
        }

        var loc = LocalizationService.Instance;
        if (localItems.Count == 0)
        {
            _dialogService.ShowWarning(loc.Get("Dup.Dialog.NoLocalTargetsTitle"), loc.Get("Dup.Dialog.NoLocalTargetsBody"));
            return;
        }

        if (!_dialogService.ShowRecycleConfirmDialog(localItems, excludedNet))
        {
            return;
        }

        var groupModels = Groups.Select(static g => g.Group).ToList();
        var selectionMap = new Dictionary<int, IReadOnlySet<DuplicateFileItem>>();
        foreach (var g in Groups)
        {
            var sel = g.Files.Where(static f => f.IsSelected && !f.IsNetwork).Select(static f => f.Item).ToHashSet();
            if (sel.Count > 0)
            {
                selectionMap[g.GroupId] = sel;
            }
        }

        var batchResult = await _safeFileOperator.MoveDuplicatesToRecycleBinAsync(groupModels, selectionMap);
        var recycledPaths = batchResult.Items
            .Where(static r => r.Status == RecycleItemStatus.Recycled)
            .Select(static r => r.FullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var groupVm in Groups.ToList())
        {
            for (int i = groupVm.Files.Count - 1; i >= 0; i--)
            {
                if (recycledPaths.Contains(groupVm.Files[i].FullPath))
                {
                    groupVm.Files.RemoveAt(i);
                }
            }
            groupVm.RefreshCounts();
            if (groupVm.Files.Count <= 1)
            {
                Groups.Remove(groupVm);
            }
        }

        UpdateSummaryCountersFromCurrentGroups();
        UpdateCheckedSummary();

        var failed = batchResult.Items.Where(static r => r.Status != RecycleItemStatus.Recycled).ToList();
        if (failed.Count == 0)
        {
            _dialogService.ShowInfo(
                loc.Get("Dup.Dialog.RecycledTitle"),
                loc.Format("Dup.Dialog.RecycledBody", batchResult.RecycledCount.ToString("N0")));
        }
        else
        {
            var detail = string.Join(Environment.NewLine, failed.Take(10).Select(static f => $"・{Path.GetFileName(f.FullPath)}: {f.Message}"));
            _dialogService.ShowWarning(
                loc.Get("Dup.Dialog.PartialRecycleTitle"),
                loc.Format("Dup.Dialog.PartialRecycleBody", batchResult.RecycledCount.ToString("N0"), failed.Count.ToString("N0"), detail));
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

    private void ApplyResultToUi(DuplicateDetectionResult result)
    {
        Groups.Clear();
        foreach (var g in result.Groups)
        {
            Groups.Add(new DuplicateGroupRowViewModel(
                g,
                onAnySelectionChanged: UpdateCheckedSummary,
                onGuardBlocked: msg => GuardNoticeText = msg));
        }

        SummaryGroupCountText = $"{result.Groups.Count:N0}";
        SummaryFileCountText = $"{result.TotalDuplicateFiles:N0}";
        SummaryReclaimableText = ByteSizeFormatter.Format(result.TotalReclaimableBytes);
        HasSkippedCloudFiles = result.SkippedCloudPlaceholderCount > 0;
        SummaryCloudSkippedText = HasSkippedCloudFiles
            ? LocalizationService.Instance.Format("Dup.Summary.CloudSkippedFormat", result.SkippedCloudPlaceholderCount.ToString("N0"))
            : string.Empty;

        SelectedGroup = Groups.FirstOrDefault();
        UpdateCheckedSummary();
    }

    private void UpdateSummaryCountersFromCurrentGroups()
    {
        SummaryGroupCountText = $"{Groups.Count:N0}";
        SummaryFileCountText = $"{Groups.Sum(static g => g.Files.Count):N0}";
        long reclaim = Groups.Sum(static g => g.FileSize * Math.Max(0, g.Files.Count - 1));
        SummaryReclaimableText = ByteSizeFormatter.Format(reclaim);
    }

    private void UpdateCheckedSummary()
    {
        var selected = Groups.SelectMany(static g => g.Files).Where(static f => f.IsSelected).ToList();
        long bytes = selected.Sum(static f => f.Item.Size);
        CheckedSummaryText = LocalizationService.Instance.Format("Dup.CheckedSummaryFormat", selected.Count.ToString("N0"), ByteSizeFormatter.Format(bytes));
        RecycleCheckedFilesCommand.NotifyCanExecuteChanged();
    }
}
