using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Settings;

namespace DiskinfoGarden.App.ViewModels;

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

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly string _logsDirectoryPath;
    private readonly Action _onClearRecentPaths;

    [ObservableProperty]
    private string _excludePatternsText;

    [ObservableProperty]
    private IoConcurrencyMode _ioConcurrencyMode;

    [ObservableProperty]
    private int _customEnumerationConcurrency;

    [ObservableProperty]
    private int _customHashConcurrency;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public bool IsCustomMode => IoConcurrencyMode == IoConcurrencyMode.Custom;

    public IReadOnlyList<KeyValuePair<IoConcurrencyMode, string>> ConcurrencyModes { get; } =
    [
        new(IoConcurrencyMode.Auto, "自動（SSD/HDD/SMBに応じて最適化）"),
        new(IoConcurrencyMode.LowLoad, "省負荷（並列度 1 に制限）"),
        new(IoConcurrencyMode.Custom, "カスタム上限を指定")
    ];

    public SettingsViewModel(
        AppSettings workingCopy,
        string logsDirectoryPath,
        Action onClearRecentPaths)
    {
        _settings = workingCopy;
        _logsDirectoryPath = logsDirectoryPath;
        _onClearRecentPaths = onClearRecentPaths;

        _excludePatternsText = string.Join(Environment.NewLine, workingCopy.ExcludePatterns);
        _ioConcurrencyMode = workingCopy.IoConcurrencyMode;
        _customEnumerationConcurrency = workingCopy.CustomEnumerationConcurrency;
        _customHashConcurrency = workingCopy.CustomHashConcurrency;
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
}
