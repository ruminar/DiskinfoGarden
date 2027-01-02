using System.Globalization;
using System.Windows;
using System.Windows.Data;
using DiskinfoGarden.Core.Localization;
using DiskinfoGarden.Core.Models;

namespace DiskinfoGarden.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not Visibility.Visible;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : value;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : value;
}

public sealed class PositiveIntToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int i && i > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class IssueKindToJapaneseConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not ScanIssueKind kind)
        {
            return value?.ToString() ?? string.Empty;
        }

        var key = kind switch
        {
            ScanIssueKind.AccessDenied => "Issues.Kind.AccessDenied",
            ScanIssueKind.Vanished => "Issues.Kind.Vanished",
            ScanIssueKind.Locked => "Issues.Kind.Locked",
            ScanIssueKind.CloudPlaceholder => "Issues.Kind.CloudPlaceholder",
            ScanIssueKind.ReparsePoint => "Issues.Kind.ReparsePoint",
            ScanIssueKind.NetworkError => "Issues.Kind.NetworkError",
            ScanIssueKind.PathTooLong => "Issues.Kind.PathTooLong",
            _ => "Issues.Kind.Other"
        };
        return LocalizationService.Instance.Get(key);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
