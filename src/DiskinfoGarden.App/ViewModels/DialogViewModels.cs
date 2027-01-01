using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskinfoGarden.App.Services;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Settings;
using DiskinfoGarden.Core.Updates;

namespace DiskinfoGarden.App.ViewModels;

public sealed record ThemeModeOption(AppThemeMode Mode, string DisplayName);

public sealed record IssueFilterOption(ScanIssueKind? Kind, string Label);

public sealed partial class ScanIssuesViewModel : ObservableObject
{
    private readonly IReadOnlyList<ScanIssue> _allIssues;

    public IReadOnlyList<IssueFilterOption> FilterOptions { get; } =
    [
        new(null, "すべて"),
        new(ScanIssueKind.AccessDenied, "アクセス拒否"),
        new(ScanIssueKind.Locked, "ロック中"),
        new(ScanIssueKind.CloudPlaceholder, "クラウド未実体"),
        new(ScanIssueKind.ReparsePoint, "シンボリックリンク/ジャンクション"),
        new(ScanIssueKind.NetworkError, "ネットワークエラー"),
        new(ScanIssueKind.Vanished, "スキャン中に消失"),
        new(ScanIssueKind.PathTooLong, "パス長超過"),
        new(ScanIssueKind.Other, "その他")
    ];

    [ObservableProperty]
    private IssueFilterOption _selectedFilter;

    public ObservableCollection<ScanIssue> FilteredIssues { get; } = [];

    public string SummaryText => $"全 {_allIssues.Count:N0} 件中 {FilteredIssues.Count:N0} 件を表示";

    public ScanIssuesViewModel(IReadOnlyList<ScanIssue> issues)
    {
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
    bool IsDirectory = false)
{
    public string FormattedSize => ByteSizeFormatter.Format(SizeBytes);
}

public sealed class RecycleConfirmViewModel
{
    public IReadOnlyList<RecycleConfirmItem> Items { get; }
    public IReadOnlyList<string> ExcludedNetworkPaths { get; }
    public bool HasExcludedNetworkPaths => ExcludedNetworkPaths.Count > 0;
    public long TotalSizeBytes { get; }
    public string HeaderSummary => $"対象 {Items.Count:N0} 件（合計 {ByteSizeFormatter.Format(TotalSizeBytes)}）をWindowsのゴミ箱へ移動します。";
    public string ExcludedNetworkNotice =>
        $"※ ネットワーク共有（UNC / マップドドライブ）上の {ExcludedNetworkPaths.Count:N0} 件は完全削除事故防止のため除外されました。エクスプローラーで開いて手動で整理してください。";

    public RecycleConfirmViewModel(
        IReadOnlyList<RecycleConfirmItem> items,
        IReadOnlyList<string> excludedNetworkPaths)
    {
        Items = items;
        ExcludedNetworkPaths = excludedNetworkPaths;
        TotalSizeBytes = items.Sum(static i => i.SizeBytes);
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
    public string DevModeWarning =>
        "※ 開発ビルド環境から実行中のため、自動上書きは無効化されています。リリースページから取得するか build.ps1 でビルドしてください。";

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
        Release = release;
        _updatesStagingDir = updatesStagingDir;
        _dialogService = dialogService;
        IsDevBuild = GitHubUpdateService.IsDevelopmentBuildDirectory(AppContext.BaseDirectory);
        VersionSummary = $"現在: v{currentVersion.Major}.{currentVersion.Minor}.{currentVersion.Build}  →  最新: v{release.VersionString}  ({ByteSizeFormatter.Format(release.AssetSize)})";
        ReleaseNotes = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? "リリースノートはありません。"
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

        IsDownloading = true;
        DownloadProgressPercent = 0;
        DownloadStatusText = "パッケージをダウンロード・SHA-256 検証中...";

        try
        {
            using var service = new GitHubUpdateService();
            var progress = new Progress<double>(ratio =>
            {
                DownloadProgressPercent = ratio * 100.0;
                DownloadStatusText = ratio >= 0.95
                    ? "SHA-256 検証および展開中..."
                    : $"ダウンロード中... {DownloadProgressPercent:F0}%";
            });

            var staged = await service.DownloadAndStageAsync(Release, _updatesStagingDir, progress);
            DownloadStatusText = "アップデータを起動して再起動します...";
            GitHubUpdateService.LaunchDetachedSelfUpdater(
                staged,
                AppContext.BaseDirectory,
                Environment.ProcessId);
            return true;
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("アップデート失敗", $"アップデートの適用準備に失敗しました:\n{ex.Message}");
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
    private AppThemeMode _themeMode;

    [ObservableProperty]
    private bool _autoCheckUpdatesOnStartup;

    [ObservableProperty]
    private bool _isCheckingUpdates;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public string CurrentVersionText { get; }

    public bool IsCustomMode => IoConcurrencyMode == IoConcurrencyMode.Custom;

    public IReadOnlyList<ThemeModeOption> ThemeModes { get; } =
    [
        new(AppThemeMode.System, "システム連動"),
        new(AppThemeMode.Light, "ライト"),
        new(AppThemeMode.Dark, "ダーク")
    ];

    public IReadOnlyList<KeyValuePair<IoConcurrencyMode, string>> ConcurrencyModes { get; } =
    [
        new(IoConcurrencyMode.Auto, "自動（SSD/HDD/SMBに応じて最適化）"),
        new(IoConcurrencyMode.LowLoad, "省負荷（並列度 1 に制限）"),
        new(IoConcurrencyMode.Custom, "カスタム上限を指定")
    ];

    public SettingsViewModel(
        AppSettings workingCopy,
        string logsDirectoryPath,
        string currentVersionText,
        Action onClearRecentPaths,
        Action onClearScanCache,
        Func<Task<string>> onCheckUpdatesAsync)
    {
        _settings = workingCopy;
        _logsDirectoryPath = logsDirectoryPath;
        CurrentVersionText = currentVersionText;
        _onClearRecentPaths = onClearRecentPaths;
        _onClearScanCache = onClearScanCache;
        _onCheckUpdatesAsync = onCheckUpdatesAsync;

        _excludePatternsText = string.Join(Environment.NewLine, workingCopy.ExcludePatterns);
        _ioConcurrencyMode = workingCopy.IoConcurrencyMode;
        _customEnumerationConcurrency = workingCopy.CustomEnumerationConcurrency;
        _customHashConcurrency = workingCopy.CustomHashConcurrency;
        _diskAnalysisCacheThresholdSeconds = workingCopy.DiskAnalysisCacheThresholdSeconds;
        _themeMode = workingCopy.ThemeMode;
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
        _settings.ThemeMode = ThemeMode;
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
        StatusMessage = "GitHub Releases を確認中...";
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
            StatusMessage = $"ログフォルダを開けませんでした: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearRecentPaths()
    {
        _onClearRecentPaths();
        StatusMessage = "最近使用したパス履歴をクリアしました。";
    }

    [RelayCommand]
    private void ClearScanCache()
    {
        _onClearScanCache();
        StatusMessage = "メモリ上のディスク分析スキャンキャッシュを一括解放しました。";
    }
}
