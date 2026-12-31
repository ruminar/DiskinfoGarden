using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskinfoGarden.App.Services;
using DiskinfoGarden.Core.Analysis;
using DiskinfoGarden.Core.Duplicates;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Operations;
using DiskinfoGarden.Core.Settings;
using Microsoft.Extensions.Logging;

namespace DiskinfoGarden.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly SettingsStore _settingsStore;
    private readonly IDialogService _dialogService;
    private readonly ILogger<MainViewModel> _logger;
    private IReadOnlyList<ScanIssue> _currentIssues = [];

    public AppSettings Settings { get; private set; }
    public DiskAnalysisViewModel DiskAnalysis { get; }
    public DuplicateFinderViewModel DuplicateFinder { get; }

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private string _statusPhase = "待機中";

    [ObservableProperty]
    private string _statusMetrics = "ファイル: 0  |  合計: 0 B  |  経過: 00:00.0";

    [ObservableProperty]
    private string _statusCurrentPath = string.Empty;

    [ObservableProperty]
    private int _issueCount;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isIndeterminateProgress;

    [ObservableProperty]
    private double _progressPercent;

    public string AppVersionText => "v0.1.0";

    public MainViewModel(
        SettingsStore settingsStore,
        IDialogService dialogService,
        IClipboardService clipboardService,
        ILoggerFactory loggerFactory)
    {
        _settingsStore = settingsStore;
        _dialogService = dialogService;
        _logger = loggerFactory.CreateLogger<MainViewModel>();

        Settings = settingsStore.Load(out bool recovered);
        if (recovered)
        {
            _logger.LogWarning("Settings file was corrupted and reset to defaults.");
        }

        var profileDetector = new StorageProfileDetector();
        var scanner = new FileSystemScanner();
        var analyzer = new DiskUsageAnalyzer(profileDetector, scanner);
        var hashService = new HashService();
        var hardLinkChecker = new HardLinkChecker();
        var duplicatePipeline = new DuplicateDetectionPipeline(profileDetector, scanner, hashService, hardLinkChecker);
        var safeFileOperator = new SafeFileOperator();

        DuplicateFinder = new DuplicateFinderViewModel(
            duplicatePipeline,
            safeFileOperator,
            dialogService,
            clipboardService,
            loggerFactory.CreateLogger<DuplicateFinderViewModel>(),
            getSettings: () => Settings,
            onStatusUpdated: UpdateStatus,
            onIssuesUpdated: UpdateIssues);

        DiskAnalysis = new DiskAnalysisViewModel(
            profileDetector,
            analyzer,
            safeFileOperator,
            dialogService,
            clipboardService,
            loggerFactory.CreateLogger<DiskAnalysisViewModel>(),
            getSettings: () => Settings,
            onAddToDuplicateFinder: folder =>
            {
                DuplicateFinder.AddTargetFolder(folder);
                SelectedTabIndex = 1;
            },
            onStatusUpdated: UpdateStatus,
            onIssuesUpdated: UpdateIssues);
    }

    private void UpdateStatus(ScanProgress progress, bool isRunning)
    {
        IsBusy = isRunning;
        StatusPhase = progress.Phase;
        StatusMetrics =
            $"ファイル: {progress.ScannedFileCount:N0}  |  合計: {ByteSizeFormatter.Format(progress.ScannedBytes)}  |  経過: {progress.Elapsed:mm\\:ss\\.f}";
        StatusCurrentPath = progress.CurrentPath;
        IssueCount = progress.IssueCount;

        if (isRunning)
        {
            if (progress.StageProgressRatio.HasValue)
            {
                IsIndeterminateProgress = false;
                ProgressPercent = progress.StageProgressRatio.Value * 100.0;
            }
            else
            {
                IsIndeterminateProgress = true;
                ProgressPercent = 0;
            }
        }
        else
        {
            IsIndeterminateProgress = false;
            ProgressPercent = 0;
        }
    }

    private void UpdateIssues(IReadOnlyList<ScanIssue> issues)
    {
        _currentIssues = issues;
        IssueCount = issues.Count;
    }

    [RelayCommand]
    private void OpenIssuesDialog()
    {
        _dialogService.ShowIssuesDialog(_currentIssues);
    }

    [RelayCommand]
    private void OpenSettingsDialog()
    {
        var copy = Settings.Clone();
        if (_dialogService.ShowSettingsDialog(copy, _settingsStore.LogsDirectoryPath, () => copy.RecentPaths.Clear()))
        {
            Settings = copy;
            SaveSettings();
        }
    }

    public void SaveSettings()
    {
        try
        {
            _settingsStore.Save(Settings);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save settings.");
        }
    }
}
