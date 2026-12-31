using System.Windows;

namespace DiskinfoGarden.App.Views;

public partial class ScanIssuesDialog : Window
{
    public ScanIssuesDialog()
    {
        InitializeComponent();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
