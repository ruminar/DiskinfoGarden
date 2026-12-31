using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DiskinfoGarden.App.ViewModels;

namespace DiskinfoGarden.App.Views;

public partial class DiskAnalysisView : UserControl
{
    public DiskAnalysisView()
    {
        InitializeComponent();
    }

    private void OnTreeToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DirectoryTreeRowViewModel row } &&
            DataContext is DiskAnalysisViewModel vm)
        {
            vm.ToggleExpandCommand.Execute(row);
            e.Handled = true;
        }
    }

    private void OnDetailGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is DiskAnalysisViewModel vm && vm.SelectedDetailItem is { IsDirectory: true } item)
        {
            vm.DrillIntoDirectory(item);
        }
    }
}
