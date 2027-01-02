using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskinfoGarden.App.Services;
using DiskinfoGarden.Core.Localization;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Operations;
using DiskinfoGarden.Core.Settings;
using DiskinfoGarden.Core.Updates;

namespace DiskinfoGarden.App.ViewModels;

public sealed record ThemeModeOption(AppThemeMode Mode, string DisplayName);

public sealed record LanguageOption(string Code, string DisplayName);

public sealed record IssueFilterOption(ScanIssueKind? Kind, string Label);

public sealed partial class ScanIssuesViewModel : ObservableObject
{
    private readonly IReadOnlyList<ScanIssue> _allIssues;

    public IReadOnlyList<IssueFilterOption> FilterOptions { get; }

    [ObservableProperty]
    private IssueFilterOption _selectedFilter;

    public ObservableCollection<ScanIssue> FilteredIssues { get; } = [];

    public string SummaryText =>
        LocalizationService.Instance.Format("Issues.SummaryFormat", _allIssues.Count.ToString("N0"), FilteredIssues.Count.ToString("N0"));

    public ScanIssuesViewModel(IReadOnlyList<ScanIssue> issues)
    {
        var loc = LocalizationService.Instance;
        FilterOptions =
        [
            new(null, loc.Get("Issues.Kind.All")),
            new(ScanIssueKind.AccessDenied, loc.Get("Issues.Kind.AccessDenied")),
            new(ScanIssueKind.Locked, loc.Get("Issues.Kind.Locked")),
            new(ScanIssueKind.CloudPlaceholder, loc.Get("Issues.Kind.CloudPlaceholder")),
            new(ScanIssueKind.ReparsePoint, loc.Get("Issues.Kind.ReparsePoint")),
            new(ScanIssueKind.NetworkError, loc.Get("Issues.Kind.NetworkError")),
            new(ScanIssueKind.Vanished, loc.Get("Issues.Kind.Vanished")),
            new(ScanIssueKind.PathTooLong, loc.Get("Issues.Kind.PathTooLong")),
            new(ScanIssueKind.Other, loc.Get("Issues.Kind.Other"))
        ];
        _allIssues = issues;
        _selectedFilter = FilterOptions[0];
        ApplyFilter();
    }

    partial void OnSelectedFilterChanged(IssueFilterOption value) => ApplyFilter();

    private void ApplyFilter()
    {
        FilteredIssues.Clear();
        foreach (var issue in _allIssues)
        {
            if (SelectedFilter.Kind is null || issue.Kind == SelectedFilter.Kind.Value)
            {
                FilteredIssues.Add(issue);
            }
        }
        OnPropertyChanged(nameof(SummaryText));
    }
}

public sealed record RecycleConfirmItem(
    string FileName,
    string FullPath,
    long SizeBytes,
    bool IsDirectory = false,
    bool IsPermanentDelete = false)
{
    public string FormattedSize => ByteSizeFormatter.Format(SizeBytes);
    public string DeleteMethodText => IsPermanentDelete
        ? LocalizationService.Instance.Get("Recycle.Method.Permanent")
        : LocalizationService.Instance.Get("Recycle.Method.RecycleBin");
}

public sealed partial class RecycleConfirmViewModel : ObservableObject
{
    public IReadOnlyList<RecycleConfirmItem> Items { get; }
    public IReadOnlyList<string> ExcludedNetworkPaths { get; }
    public bool HasExcludedNetworkPaths => ExcludedNetworkPaths.Count > 0;
    public long TotalSizeBytes { get; }
    public bool IsPermanentDeleteOnly { get; }
    public int PermanentDeleteCount { get; }
    public bool HasPermanentDeleteItems => IsPermanentDeleteOnly || PermanentDeleteCount > 0;
    public bool HasFullGroupWarning { get; }
    public bool HasUnverifiedRetentionWarning { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirm))]
    private bool _confirmPermanentDelete;

    public bool CanConfirm => !HasPermanentDeleteItems || ConfirmPermanentDelete;

    public string DialogTitle => IsPermanentDeleteOnly
        ? LocalizationService.Instance.Get("Recycle.PermanentFallbackTitle")
        : LocalizationService.Instance.Get("Recycle.Title");

    public string HeaderSummary => IsPermanentDeleteOnly
        ? LocalizationService.Instance.Format("Recycle.PermanentHeaderSummaryFormat", Items.Count.ToString("N0"), ByteSizeFormatter.Format(TotalSizeBytes))
        : LocalizationService.Instance.Format("Recycle.HeaderSummaryFormat", Items.Count.ToString("N0"), ByteSizeFormatter.Format(TotalSizeBytes));

    public string SafetyNoteText => IsPermanentDeleteOnly
        ? LocalizationService.Instance.Get("Recycle.PermanentSafetyNote")
        : LocalizationService.Instance.Get("Recycle.SafetyNote");

    public string ExcludedNetworkNotice =>
        LocalizationService.Instance.Format("Recycle.ExcludedNetworkNoticeFormat", ExcludedNetworkPaths.Count.ToString("N0"));

    public string FullGroupWarningText { get; }
    public string UnverifiedRetentionWarningText { get; }
    public string PermanentDeleteWarningText { get; }

    public string ConfirmButtonText
    {
        get
        {
            var loc = LocalizationService.Instance;
            if (HasPermanentDeleteItems && PermanentDeleteCount == Items.Count)
            {
                return loc.Get("Recycle.ConfirmPermanent");
            }
            if (HasPermanentDeleteItems)
            {
                return loc.Get("Recycle.ConfirmMixed");
            }
            return loc.Get("Recycle.Confirm");
        }
    }

    public RecycleConfirmViewModel(
        IReadOnlyList<RecycleConfirmItem> items,
        IReadOnlyList<string> excludedNetworkPaths,
        DeletionSafetyReport? safetyReport = null,
        bool isPermanentDeleteOnly = false)
    {
        var loc = LocalizationService.Instance;
        Items = items;
        ExcludedNetworkPaths = excludedNetworkPaths;
        TotalSizeBytes = items.Sum(static i => i.SizeBytes);
        IsPermanentDeleteOnly = isPermanentDeleteOnly;
        PermanentDeleteCount = isPermanentDeleteOnly
            ? items.Count
            : items.Count(static i => i.IsPermanentDelete);

        HasFullGroupWarning = safetyReport is { FullGroupDeletionGroupCount: > 0 };
        FullGroupWarningText = HasFullGroupWarning
            ? loc.Format("Recycle.Warn.FullGroupFormat", safetyReport!.FullGroupDeletionGroupCount.ToString("N0"))
            : string.Empty;

        HasUnverifiedRetentionWarning = safetyReport is { UnverifiedRetentionFileCount: > 0 };
        UnverifiedRetentionWarningText = HasUnverifiedRetentionWarning
            ? loc.Format("Recycle.Warn.UnverifiedRetentionFormat", safetyReport!.UnverifiedRetentionFileCount.ToString("N0"))
            : string.Empty;

        PermanentDeleteWarningText = isPermanentDeleteOnly
            ? loc.Format("Recycle.Warn.PermanentFallbackFormat", items.Count.ToString("N0"))
            : PermanentDeleteCount > 0
                ? loc.Format("Recycle.Warn.PermanentNetworkFormat", PermanentDeleteCount.ToString("N0"))
                : string.Empty;
    }
}

public sealed partial class UpdateAvailableViewModel : ObservableObject
{
    private readonly string _updatesStagingDir;
    private readonly IDialogService _dialogService;

    public UpdateReleaseInfo Release { get; }
    public string VersionSummary { get; }
    public string ReleaseNotes { get; }
    public bool IsDevBuild { get; }
    public string DevModeWarning => LocalizationService.Instance.Get("Update.DevModeWarning");

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private double _downloadProgressPercent;

    [ObservableProperty]
    private string _downloadStatusText = string.Empty;

    public bool IsNotDownloading => !IsDownloading;
    public bool CanApplyUpdate => !IsDownloading && !IsDevBuild;

    public UpdateAvailableViewModel(
        UpdateReleaseInfo release,
        Version currentVersion,
        string updatesStagingDir,
        IDialogService dialogService)
    {
        var loc = LocalizationService.Instance;
        Release = release;
        _updatesStagingDir = updatesStagingDir;
        _dialogService = dialogService;
        IsDevBuild = GitHubUpdateService.IsDevelopmentBuildDirectory(AppContext.BaseDirectory);
        VersionSummary = loc.Format(
            "Update.VersionSummaryFormat",
            $"{currentVersion.Major}.{currentVersion.Minor}.{currentVersion.Build}",
            release.VersionString,
            ByteSizeFormatter.Format(release.AssetSize));
        ReleaseNotes = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? loc.Get("Update.NoReleaseNotes")
            : release.ReleaseNotes;
    }

    partial void OnIsDownloadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotDownloading));
        OnPropertyChanged(nameof(CanApplyUpdate));
    }

    public async Task<bool> DownloadAndApplyAsync()
    {
        if (!CanApplyUpdate)
        {
            return false;
        }

        var loc = LocalizationService.Instance;
        IsDownloading = true;
        DownloadProgressPercent = 0;
        DownloadStatusText = loc.Get("Update.DownloadingInitial");

        try
        {
            using var service = new GitHubUpdateService();
            var progress = new Progress<double>(ratio =>
            {
                DownloadProgressPercent = ratio * 100.0;
                DownloadStatusText = ratio >= 0.95
                    ? loc.Get("Update.VerifyingAndExtracting")
                    : loc.Format("Update.DownloadingPercentFormat", DownloadProgressPercent);
            });

            var staged = await service.DownloadAndStageAsync(Release, _updatesStagingDir, progress);
            DownloadStatusText = loc.Get("Update.LaunchingUpdater");
            GitHubUpdateService.LaunchDetachedSelfUpdater(
                staged,
                GitHubUpdateService.ResolveInstallationRoot(AppContext.BaseDirectory),
                Environment.ProcessId);
            return true;
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(
                loc.Get("Update.ApplyFailedTitle"),
                loc.Format("Update.ApplyFailedBodyFormat", ex.Message));
            return false;
        }
        finally
        {
            IsDownloading = false;
        }
    }
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly string _logsDirectoryPath;
    private readonly Action _onClearRecentPaths;
    private readonly Action _onClearScanCache;
    private readonly Func<Task<string>> _onCheckUpdatesAsync;

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private string _excludePatternsText;

    [ObservableProperty]
    private IoConcurrencyMode _ioConcurrencyMode;

    [ObservableProperty]
    private int _customEnumerationConcurrency;

    [ObservableProperty]
    private int _customHashConcurrency;

    [ObservableProperty]
    private int _diskAnalysisCacheThresholdSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFiniteThresholdEnabled))]
    private bool _fullCheckUnlimited;

    [ObservableProperty]
    private int _fullCheckThresholdMiB;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QuickCheckTotalReadSummaryText))]
    private int _quickCheckSegmentSizeKiB;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QuickCheckTotalReadSummaryText))]
    private int _quickCheckSegmentCount;

    [ObservableProperty]
    private bool _detectSuspectedCorruption;

    public bool IsFiniteThresholdEnabled => !FullCheckUnlimited;

    public string QuickCheckTotalReadSummaryText
    {
        get
        {
            int segKiB = Math.Clamp(QuickCheckSegmentSizeKiB, AppSettings.MinQuickCheckSegmentSizeKiB, AppSettings.MaxQuickCheckSegmentSizeKiB);
            int segCount = Math.Clamp(QuickCheckSegmentCount, AppSettings.MinQuickCheckSegmentCount, AppSettings.MaxQuickCheckSegmentCount);
            long totalKiB = (long)segKiB * segCount;
            string formatted = totalKiB < 1024
                ? $"{totalKiB:N0} KiB"
                : $"{totalKiB / 1024.0:0.##} MiB";
            return LocalizationService.Instance.Format("Settings.QuickCheckTotalReadFormat", formatted);
        }
    }

    [ObservableProperty]
    private AppThemeMode _themeMode;

    [ObservableProperty]
    private string _selectedLanguageCode;

    [ObservableProperty]
    private bool _autoCheckUpdatesOnStartup;

    [ObservableProperty]
    private bool _isCheckingUpdates;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public string CurrentVersionText { get; }

    public bool IsCustomMode => IoConcurrencyMode == IoConcurrencyMode.Custom;

    public IReadOnlyList<LanguageOption> LanguageOptions { get; }

    public IReadOnlyList<ThemeModeOption> ThemeModes { get; }

    public IReadOnlyList<KeyValuePair<IoConcurrencyMode, string>> ConcurrencyModes { get; }

    public SettingsViewModel(
        AppSettings workingCopy,
        string logsDirectoryPath,
        string currentVersionText,
        Action onClearRecentPaths,
        Action onClearScanCache,
        Func<Task<string>> onCheckUpdatesAsync,
        int initialTabIndex = 0)
    {
        var loc = LocalizationService.Instance;
        _settings = workingCopy;
        _logsDirectoryPath = logsDirectoryPath;
        CurrentVersionText = currentVersionText;
        _onClearRecentPaths = onClearRecentPaths;
        _onClearScanCache = onClearScanCache;
        _onCheckUpdatesAsync = onCheckUpdatesAsync;
        _selectedTabIndex = Math.Clamp(initialTabIndex, 0, 3);

        var langs = new List<LanguageOption>
        {
            new(LocalizationService.SystemSettingValue, loc.Get("Settings.LanguageSystemOption"))
        };
        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            langs.Add(new LanguageOption(lang.Code, lang.NativeName));
        }
        LanguageOptions = langs;

        ThemeModes =
        [
            new(AppThemeMode.System, loc.Get("Main.Theme.System")),
            new(AppThemeMode.Light, loc.Get("Main.Theme.Light")),
            new(AppThemeMode.Dark, loc.Get("Main.Theme.Dark"))
        ];

        ConcurrencyModes =
        [
            new(IoConcurrencyMode.Auto, loc.Get("Settings.IoMode.Auto")),
            new(IoConcurrencyMode.LowLoad, loc.Get("Settings.IoMode.LowLoad")),
            new(IoConcurrencyMode.Custom, loc.Get("Settings.IoMode.Custom"))
        ];

        _excludePatternsText = string.Join(Environment.NewLine, workingCopy.ExcludePatterns);
        _ioConcurrencyMode = workingCopy.IoConcurrencyMode;
        _customEnumerationConcurrency = workingCopy.CustomEnumerationConcurrency;
        _customHashConcurrency = workingCopy.CustomHashConcurrency;
        _diskAnalysisCacheThresholdSeconds = workingCopy.DiskAnalysisCacheThresholdSeconds;
        _fullCheckUnlimited = workingCopy.FullCheckUnlimited;
        _fullCheckThresholdMiB = workingCopy.FullCheckThresholdMiB;
        _quickCheckSegmentSizeKiB = workingCopy.QuickCheckSegmentSizeKiB;
        _quickCheckSegmentCount = workingCopy.QuickCheckSegmentCount;
        _detectSuspectedCorruption = workingCopy.DetectSuspectedCorruption;
        _themeMode = workingCopy.ThemeMode;
        _selectedLanguageCode = string.IsNullOrWhiteSpace(workingCopy.UiLanguage)
            ? LocalizationService.SystemSettingValue
            : workingCopy.UiLanguage;
        _autoCheckUpdatesOnStartup = workingCopy.AutoCheckUpdatesOnStartup;
    }

    partial void OnIoConcurrencyModeChanged(IoConcurrencyMode value)
    {
        OnPropertyChanged(nameof(IsCustomMode));
    }

    public void ApplyToSettings()
    {
        _settings.ExcludePatterns = ExcludePatternsText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _settings.IoConcurrencyMode = IoConcurrencyMode;
        _settings.CustomEnumerationConcurrency = Math.Clamp(CustomEnumerationConcurrency, 1, 32);
        _settings.CustomHashConcurrency = Math.Clamp(CustomHashConcurrency, 1, 32);
        _settings.DiskAnalysisCacheThresholdSeconds = Math.Clamp(DiskAnalysisCacheThresholdSeconds, 0, 3600);
        _settings.FullCheckUnlimited = FullCheckUnlimited;
        _settings.FullCheckThresholdMiB = Math.Clamp(
            FullCheckThresholdMiB,
            AppSettings.MinFullCheckThresholdMiB,
            AppSettings.MaxFullCheckThresholdMiB);
        _settings.QuickCheckSegmentSizeKiB = Math.Clamp(
            QuickCheckSegmentSizeKiB,
            AppSettings.MinQuickCheckSegmentSizeKiB,
            AppSettings.MaxQuickCheckSegmentSizeKiB);
        _settings.QuickCheckSegmentCount = Math.Clamp(
            QuickCheckSegmentCount,
            AppSettings.MinQuickCheckSegmentCount,
            AppSettings.MaxQuickCheckSegmentCount);
        _settings.DetectSuspectedCorruption = DetectSuspectedCorruption;
        _settings.ThemeMode = ThemeMode;
        _settings.UiLanguage = SelectedLanguageCode;
        _settings.AutoCheckUpdatesOnStartup = AutoCheckUpdatesOnStartup;
    }

    [RelayCommand]
    private async Task CheckForUpdatesNowAsync()
    {
        if (IsCheckingUpdates)
        {
            return;
        }

        IsCheckingUpdates = true;
        StatusMessage = LocalizationService.Instance.Get("Settings.Status.CheckingUpdates");
        try
        {
            StatusMessage = await _onCheckUpdatesAsync();
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(_logsDirectoryPath);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{_logsDirectoryPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = LocalizationService.Instance.Format("Settings.Status.OpenLogsErrorFormat", ex.Message);
        }
    }

    [RelayCommand]
    private void ClearRecentPaths()
    {
        _onClearRecentPaths();
        StatusMessage = LocalizationService.Instance.Get("Settings.Status.RecentPathsCleared");
    }

    [RelayCommand]
    private void ClearScanCache()
    {
        _onClearScanCache();
        StatusMessage = LocalizationService.Instance.Get("Settings.Status.ScanCacheCleared");
    }
}
