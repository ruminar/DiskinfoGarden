using System.ComponentModel;
using System.Windows;
using DiskinfoGarden.App.ViewModels;

namespace DiskinfoGarden.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        ApplySavedWindowBounds();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closing += OnWindowClosing;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedTabIndex))
        {
            DiskNavButton.IsChecked = _viewModel.SelectedTabIndex == 0;
            DuplicateNavButton.IsChecked = _viewModel.SelectedTabIndex == 1;
        }
    }

    private void OnSelectDiskTabClick(object sender, RoutedEventArgs e) => _viewModel.SelectedTabIndex = 0;

    private void OnSelectDuplicateTabClick(object sender, RoutedEventArgs e) => _viewModel.SelectedTabIndex = 1;

    private void ApplySavedWindowBounds()
    {
        var s = _viewModel.Settings;
        if (s.WindowWidth >= MinWidth)
        {
            Width = s.WindowWidth;
        }
        if (s.WindowHeight >= MinHeight)
        {
            Height = s.WindowHeight;
        }
        if (s.WindowLeft.HasValue && s.WindowTop.HasValue &&
            s.WindowLeft.Value >= SystemParameters.VirtualScreenLeft - 50 &&
            s.WindowTop.Value >= SystemParameters.VirtualScreenTop - 50 &&
            s.WindowLeft.Value < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 &&
            s.WindowTop.Value < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = s.WindowLeft.Value;
            Top = s.WindowTop.Value;
        }
        if (s.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        var s = _viewModel.Settings;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        s.WindowWidth = bounds.Width;
        s.WindowHeight = bounds.Height;
        s.WindowLeft = bounds.Left;
        s.WindowTop = bounds.Top;
        _viewModel.SaveSettings();
    }
}
