using System.Windows;

namespace DiskinfoGarden.App.Views;

public partial class RecycleConfirmDialog : Window
{
    public RecycleConfirmDialog()
    {
        InitializeComponent();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
