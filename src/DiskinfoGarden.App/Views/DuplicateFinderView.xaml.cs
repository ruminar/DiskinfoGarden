using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DiskinfoGarden.App.ViewModels;

namespace DiskinfoGarden.App.Views;

public partial class DuplicateFinderView : UserControl
{
    public DuplicateFinderView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is DuplicateFinderViewModel oldVm)
        {
            oldVm.PropertyChanged -= OnVmPropertyChanged;
        }
        if (e.NewValue is DuplicateFinderViewModel newVm)
        {
            newVm.PropertyChanged += OnVmPropertyChanged;
            ApplySplitLayout(newVm.IsHorizontalSplit);
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DuplicateFinderViewModel.IsHorizontalSplit) &&
            DataContext is DuplicateFinderViewModel vm)
        {
            ApplySplitLayout(vm.IsHorizontalSplit);
        }
    }

    private void ApplySplitLayout(bool horizontal)
    {
        if (horizontal)
        {
            // Left / Right side-by-side split
            TopRowDef.Height = new GridLength(1, GridUnitType.Star);
            MidRowDef.Height = new GridLength(0);
            BottomRowDef.Height = new GridLength(0);
            BottomRowDef.MinHeight = 0;

            LeftColDef.Width = new GridLength(1, GridUnitType.Star);
            LeftColDef.MinWidth = 280;
            MidColDef.Width = new GridLength(6);
            RightColDef.Width = new GridLength(1.15, GridUnitType.Star);
            RightColDef.MinWidth = 300;

            Grid.SetRow(GroupsPane, 0);
            Grid.SetColumn(GroupsPane, 0);
            Grid.SetRow(FilesPane, 0);
            Grid.SetColumn(FilesPane, 2);

            VerticalSplitter.Visibility = Visibility.Collapsed;
            HorizontalSplitter.Visibility = Visibility.Visible;
        }
        else
        {
            // Top / Bottom stacked split
            LeftColDef.Width = new GridLength(1, GridUnitType.Star);
            LeftColDef.MinWidth = 0;
            MidColDef.Width = new GridLength(0);
            RightColDef.Width = new GridLength(0);
            RightColDef.MinWidth = 0;

            TopRowDef.Height = new GridLength(1, GridUnitType.Star);
            MidRowDef.Height = new GridLength(6);
            BottomRowDef.Height = new GridLength(1, GridUnitType.Star);
            BottomRowDef.MinHeight = 140;

            Grid.SetRow(GroupsPane, 0);
            Grid.SetColumn(GroupsPane, 0);
            Grid.SetRow(FilesPane, 2);
            Grid.SetColumn(FilesPane, 0);

            VerticalSplitter.Visibility = Visibility.Visible;
            HorizontalSplitter.Visibility = Visibility.Collapsed;
        }
    }

    private void OnFilesDataGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not DuplicateFinderViewModel vm)
        {
            return;
        }

        // Ignore double-clicks originating from CheckBox, column headers, or scrollbars.
        var current = e.OriginalSource as DependencyObject;
        DataGridRow? clickedRow = null;
        while (current is not null)
        {
            if (current is CheckBox || current is DataGridColumnHeader || current is ScrollBar)
            {
                return;
            }
            if (current is DataGridRow row)
            {
                clickedRow = row;
                break;
            }
            current = VisualTreeHelper.GetParent(current);
        }

        if (clickedRow?.Item is DuplicateFileRowViewModel fileRow)
        {
            vm.OpenFileCommand.Execute(fileRow.FullPath);
            e.Handled = true;
        }
    }

    private void OnTargetListDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnTargetListDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not DuplicateFinderViewModel vm)
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] droppedPaths)
        {
            foreach (var p in droppedPaths)
            {
                if (Directory.Exists(p))
                {
                    vm.AddTargetFolder(p);
                }
                else if (File.Exists(p))
                {
                    var parent = Path.GetDirectoryName(p);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        vm.AddTargetFolder(parent);
                    }
                }
            }
        }
    }
}
