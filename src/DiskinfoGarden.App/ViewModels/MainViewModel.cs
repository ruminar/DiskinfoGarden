using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskinfoGarden.App.Services;
using DiskinfoGarden.Core.Analysis;
using DiskinfoGarden.Core.Duplicates;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Localization;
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
    private ScanProgress? _lastProgress;
    private bool _checkingUpdate;

    public AppSettings Settings { get; private set; }
    public DiskAnalysisViewModel DiskAnalysis { get; }
    public DuplicateFinderViewModel DuplicateFinder { get; }

    public ImageSource? AppIcon => AppIconService.CurrentIcon;
    public Version CurrentVersion { get; }
    public string AppVersionText => $"v{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    [ObservableProperty]
    private IReadOnlyList<ThemeModeOption> _themeModeOptions = [];

    [ObservableProperty]
    private AppThemeMode _selectedThemeMode;

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private string _statusPhase = string.Empty;

    [ObservableProperty]
    private string _statusMetrics = string.Empty;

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

        RebuildLocalizedStrings();
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;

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
            onIssuesUpdated: UpdateIssues,
            onOpenSettings: () => OpenSettingsDialogAtTab(initialTabIndex: 3),
            onSaveSettings: SaveSettings);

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

    private void OnLanguageChanged(object? sender, string languageCode)
    {
        var currentTheme = SelectedThemeMode;
        RebuildLocalizedStrings();
        // Force ComboBox selection re-sync after options list update
        OnPropertyChanged(nameof(SelectedThemeMode));
        SelectedThemeMode = currentTheme;
    }

    private void RebuildLocalizedStrings()
    {
        var loc = LocalizationService.Instance;
        ThemeModeOptions =
        [
            new(AppThemeMode.System, loc.Get("Main.Theme.System")),
            new(AppThemeMode.Light, loc.Get("Main.Theme.Light")),
            new(AppThemeMode.Dark, loc.Get("Main.Theme.Dark"))
        ];

        if (_lastProgress is null)
        {
            StatusPhase = loc.Get("Main.Status.Idle");
            StatusMetrics = loc.Format("Main.Status.MetricsFormat", "0", ByteSizeFormatter.Format(0), "00:00.0");
        }
        else
        {
            StatusMetrics = loc.Format(
                "Main.Status.MetricsFormat",
                _lastProgress.ScannedFileCount.ToString("N0"),
                ByteSizeFormatter.Format(_lastProgress.ScannedBytes),
                _lastProgress.Elapsed.ToString(@"mm\:ss\.f"));
            if (!IsBusy)
            {
                StatusPhase = loc.Get("Main.Status.Idle");
            }
        }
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
        _lastProgress = progress;
        IsBusy = isRunning;
        StatusPhase = progress.Phase;
        StatusMetrics = LocalizationService.Instance.Format(
            "Main.Status.MetricsFormat",
            progress.ScannedFileCount.ToString("N0"),
            ByteSizeFormatter.Format(progress.ScannedBytes),
            progress.Elapsed.ToString(@"mm\:ss\.f"));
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
        var loc = LocalizationService.Instance;
        if (_checkingUpdate)
        {
            return loc.Get("Update.CheckingBusy");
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
                var upToDateMsg = loc.Format("Update.AlreadyLatestFormat", AppVersionText);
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
                return loc.Get("Update.ApplyingStatus");
            }

            return loc.Format("Update.AvailableStatusFormat", release.VersionString);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update check failed (automatic={Automatic})", automatic);
            return automatic
                ? string.Empty
                : loc.Format("Update.CheckFailedFormat", ex.Message);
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
    private void OpenSettingsDialog() => OpenSettingsDialogAtTab(initialTabIndex: 0);

    private void OpenSettingsDialogAtTab(int initialTabIndex)
    {
        var copy = Settings.Clone();
        if (_dialogService.ShowSettingsDialog(
            copy,
            _settingsStore.LogsDirectoryPath,
            AppVersionText,
            () => copy.RecentPaths.Clear(),
            () => DiskAnalysis.ClearAllCaches(),
            () => CheckForUpdatesAsync(automatic: false),
            initialTabIndex))
        {
            Settings = copy;
            LocalizationService.Instance.ApplyLanguage(copy.UiLanguage);
            SelectedThemeMode = copy.ThemeMode;
            DiskAnalysis.SyncRecentPathsFromSettings();
            DuplicateFinder.RefreshSettingsSummary();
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
