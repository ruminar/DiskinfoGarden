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

    private void OnDeleteRecentPathMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: string path } &&
            DataContext is DiskAnalysisViewModel vm)
        {
            e.Handled = true;
            vm.RemoveRecentPath(path);
        }
    }

    private void OnTargetPathSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 &&
            e.AddedItems[0] is string selectedPath &&
            DataContext is DiskAnalysisViewModel vm)
        {
            vm.OnRecentPathSelected(selectedPath);
        }
    }

    private void OnTargetPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter &&
            DataContext is DiskAnalysisViewModel vm &&
            vm.StartAnalysisCommand.CanExecute(null))
        {
            TargetPathComboBox.IsDropDownOpen = false;
            vm.StartAnalysisCommand.Execute(null);
            e.Handled = true;
        }
    }
}
