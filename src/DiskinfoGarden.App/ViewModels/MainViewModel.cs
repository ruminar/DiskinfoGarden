using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskinfoGarden.App.Services;
using DiskinfoGarden.Core.Analysis;
using DiskinfoGarden.Core.Duplicates;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Operations;
using DiskinfoGarden.Core.Settings;
using DiskinfoGarden.Core.Updates;
using Microsoft.Extensions.Logging;

namespace DiskinfoGarden.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly SettingsStore _settingsStore;
    private readonly IDialogService _dialogService;
    private readonly ILogger<MainViewModel> _logger;
    private IReadOnlyList<ScanIssue> _currentIssues = [];
    private bool _checkingUpdate;

    public AppSettings Settings { get; private set; }
    public DiskAnalysisViewModel DiskAnalysis { get; }
    public DuplicateFinderViewModel DuplicateFinder { get; }

    public ImageSource? AppIcon => AppIconService.CurrentIcon;
    public Version CurrentVersion { get; }
    public string AppVersionText => $"v{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    public IReadOnlyList<ThemeModeOption> ThemeModeOptions { get; } =
    [
        new(AppThemeMode.System, "システム連動"),
        new(AppThemeMode.Light, "ライト"),
        new(AppThemeMode.Dark, "ダーク")
    ];

    [ObservableProperty]
    private AppThemeMode _selectedThemeMode;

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

    public MainViewModel(
        SettingsStore settingsStore,
        AppSettings preloadedSettings,
        IDialogService dialogService,
        IClipboardService clipboardService,
        ILoggerFactory loggerFactory)
    {
        _settingsStore = settingsStore;
        _dialogService = dialogService;
        _logger = loggerFactory.CreateLogger<MainViewModel>();

        Settings = preloadedSettings;
        _selectedThemeMode = preloadedSettings.ThemeMode;
        CurrentVersion = GitHubUpdateService.GetCurrentVersion(typeof(MainViewModel).Assembly);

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
            onSaveSettings: SaveSettings,
            onAddToDuplicateFinder: folder =>
            {
                DuplicateFinder.AddTargetFolder(folder);
                SelectedTabIndex = 1;
            },
            onStatusUpdated: UpdateStatus,
            onIssuesUpdated: UpdateIssues);
    }

    partial void OnSelectedThemeModeChanged(AppThemeMode value)
    {
        if (Settings.ThemeMode != value)
        {
            Settings.ThemeMode = value;
            SaveSettings();
        }
        ThemeService.ApplyTheme(value);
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

    public async Task<string> CheckForUpdatesAsync(bool automatic)
    {
        if (_checkingUpdate)
        {
            return "アップデート確認中です。";
        }

        if (automatic && !Settings.AutoCheckUpdatesOnStartup)
        {
            return string.Empty;
        }

        _checkingUpdate = true;
        try
        {
            using var service = new GitHubUpdateService();
            var release = await service.CheckForUpdateAsync(CurrentVersion);
            if (release is null)
            {
                var upToDateMsg = $"最新バージョン（{AppVersionText}）です。";
                if (!automatic)
                {
                    _logger.LogInformation("No updates available (current {Version}).", AppVersionText);
                }
                return upToDateMsg;
            }

            _logger.LogInformation("Update found: {Latest} (current {Current})", release.VersionString, AppVersionText);
            var updatesStagingDir = Path.Combine(
                Path.GetDirectoryName(_settingsStore.SettingsFilePath) ?? Path.GetTempPath(),
                "updates");

            bool updateLaunched = _dialogService.ShowUpdateAvailableDialog(release, CurrentVersion, updatesStagingDir);
            if (updateLaunched)
            {
                SaveSettings();
                Application.Current?.Shutdown(0);
                return "アップデートを適用して再起動しています...";
            }

            return $"新バージョン v{release.VersionString} が利用可能です。";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update check failed (automatic={Automatic})", automatic);
            return automatic
                ? string.Empty
                : $"更新の確認に失敗しました: {ex.Message}";
        }
        finally
        {
            _checkingUpdate = false;
        }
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
        if (_dialogService.ShowSettingsDialog(
            copy,
            _settingsStore.LogsDirectoryPath,
            AppVersionText,
            () => copy.RecentPaths.Clear(),
            () => DiskAnalysis.ClearAllCaches(),
            () => CheckForUpdatesAsync(automatic: false)))
        {
            Settings = copy;
            SelectedThemeMode = copy.ThemeMode;
            DiskAnalysis.SyncRecentPathsFromSettings();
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
