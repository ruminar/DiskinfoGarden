using System.Windows;
using DiskinfoGarden.App.ViewModels;
using DiskinfoGarden.App.Views;
using DiskinfoGarden.Core.Localization;
using DiskinfoGarden.Core.Models;
using DiskinfoGarden.Core.Operations;
using DiskinfoGarden.Core.Settings;
using DiskinfoGarden.Core.Updates;
using Microsoft.Win32;

namespace DiskinfoGarden.App.Services;

public interface IClipboardService
{
    void SetText(string text);
}

public sealed class ClipboardService : IClipboardService
{
    public void SetText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            // Ignore clipboard contention errors.
        }
    }
}

public interface IDialogService
{
    string? BrowseFolder(string? initialDirectory = null, string? title = null);
    string? SaveCsvFile(string defaultFileName);
    void ShowIssuesDialog(IReadOnlyList<ScanIssue> issues);
    bool ShowRecycleConfirmDialog(
        IReadOnlyList<RecycleConfirmItem> items,
        IReadOnlyList<string> excludedNetworkPaths,
        DeletionSafetyReport? safetyReport = null,
        bool isPermanentDeleteOnly = false);
    bool ShowConfirm(string title, string message, bool isWarning = false);
    bool ShowSettingsDialog(
        AppSettings workingCopy,
        string logsDirectoryPath,
        string currentVersionText,
        Action onClearRecentPaths,
        Action onClearScanCache,
        Func<Task<string>> onCheckUpdatesAsync,
        int initialTabIndex = 0);
    bool ShowUpdateAvailableDialog(UpdateReleaseInfo release, Version currentVersion, string updatesStagingDir);
    void ShowInfo(string title, string message);
    void ShowWarning(string title, string message);
    void ShowError(string title, string message);
}

public sealed class DialogService : IDialogService
{
    private static Window? Owner => Application.Current?.MainWindow;

    public string? BrowseFolder(string? initialDirectory = null, string? title = null)
    {
        var dialog = new OpenFolderDialog
        {
            Title = string.IsNullOrWhiteSpace(title)
                ? LocalizationService.Instance.Get("Common.BrowseFolderTitle")
                : title,
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory) && System.IO.Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        return dialog.ShowDialog(Owner) == true ? dialog.FolderName : null;
    }

    public string? SaveCsvFile(string defaultFileName)
    {
        var dialog = new SaveFileDialog
        {
            Title = LocalizationService.Instance.Get("Common.SaveCsvTitle"),
            Filter = LocalizationService.Instance.Get("Common.SaveCsvFilter"),
            FileName = defaultFileName,
            DefaultExt = ".csv",
            AddExtension = true
        };

        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public void ShowIssuesDialog(IReadOnlyList<ScanIssue> issues)
    {
        var vm = new ScanIssuesViewModel(issues);
        var window = new ScanIssuesDialog
        {
            Owner = Owner,
            DataContext = vm
        };
        window.ShowDialog();
    }

    public bool ShowRecycleConfirmDialog(
        IReadOnlyList<RecycleConfirmItem> items,
        IReadOnlyList<string> excludedNetworkPaths,
        DeletionSafetyReport? safetyReport = null,
        bool isPermanentDeleteOnly = false)
    {
        var vm = new RecycleConfirmViewModel(items, excludedNetworkPaths, safetyReport, isPermanentDeleteOnly);
        var window = new RecycleConfirmDialog
        {
            Owner = Owner,
            DataContext = vm
        };
        return window.ShowDialog() == true;
    }

    public bool ShowConfirm(string title, string message, bool isWarning = false) =>
        MessageBox.Show(
            Owner,
            message,
            title,
            MessageBoxButton.YesNo,
            isWarning ? MessageBoxImage.Warning : MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;

    public bool ShowSettingsDialog(
        AppSettings workingCopy,
        string logsDirectoryPath,
        string currentVersionText,
        Action onClearRecentPaths,
        Action onClearScanCache,
        Func<Task<string>> onCheckUpdatesAsync,
        int initialTabIndex = 0)
    {
        var vm = new SettingsViewModel(
            workingCopy,
            logsDirectoryPath,
            currentVersionText,
            onClearRecentPaths,
            onClearScanCache,
            onCheckUpdatesAsync,
            initialTabIndex);
        var window = new SettingsDialog
        {
            Owner = Owner,
            DataContext = vm
        };
        return window.ShowDialog() == true;
    }

    public bool ShowUpdateAvailableDialog(UpdateReleaseInfo release, Version currentVersion, string updatesStagingDir)
    {
        var vm = new UpdateAvailableViewModel(release, currentVersion, updatesStagingDir, this);
        var window = new UpdateAvailableDialog
        {
            Owner = Owner,
            DataContext = vm
        };
        window.ShowDialog();
        return window.UpdateLaunched;
    }

    public void ShowInfo(string title, string message) =>
        MessageBox.Show(Owner, message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    public void ShowWarning(string title, string message) =>
        MessageBox.Show(Owner, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);

    public void ShowError(string title, string message) =>
        MessageBox.Show(Owner, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
}
