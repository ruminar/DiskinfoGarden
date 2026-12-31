using System.Diagnostics;
using System.Windows;
using DiskinfoGarden.App.ViewModels;

namespace DiskinfoGarden.App.Views;

public partial class UpdateAvailableDialog : Window
{
    public bool UpdateLaunched { get; private set; }

    public UpdateAvailableDialog()
    {
        InitializeComponent();
    }

    private void OnOpenReleasePageClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is UpdateAvailableViewModel vm && !string.IsNullOrWhiteSpace(vm.Release.HtmlUrl))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = vm.Release.HtmlUrl,
                UseShellExecute = true
            });
        }
    }

    private async void OnApplyUpdateClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not UpdateAvailableViewModel vm)
        {
            return;
        }

        bool launched = await vm.DownloadAndApplyAsync();
        if (launched)
        {
            UpdateLaunched = true;
            DialogResult = true;
            Close();
        }
    }
}
