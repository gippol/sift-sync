using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using SiftSync.App.ViewModels;
using SiftSync.Core.Models;

namespace SiftSync.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility v && (Invert ? v != Visibility.Visible : v == Visibility.Visible);
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var hasValue = value is not null && (value is not string s || !string.IsNullOrWhiteSpace(s));
        if (Invert)
        {
            hasValue = !hasValue;
        }

        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class FileSyncStatusToBadgeBackgroundConverter : IValueConverter
{
    private static readonly SolidColorBrush SyncedBg = CreateBrush("#E6F4EA");
    private static readonly SolidColorBrush PendingBg = CreateBrush("#FFF4CC");
    private static readonly SolidColorBrush ExcludedBg = CreateBrush("#E4E4E4");
    private static readonly SolidColorBrush ErrorBg = CreateBrush("#FFE4E4");
    private static readonly SolidColorBrush TransparentBg = Brushes.Transparent;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is FileSyncStatus status
            ? status switch
            {
                FileSyncStatus.Synced => SyncedBg,
                FileSyncStatus.MissingInTarget or FileSyncStatus.OutOfSync => PendingBg,
                FileSyncStatus.Excluded => ExcludedBg,
                FileSyncStatus.Error => ErrorBg,
                _ => TransparentBg
            }
            : TransparentBg;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static SolidColorBrush CreateBrush(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }
}

public sealed class FileSyncStatusToBadgeForegroundConverter : IValueConverter
{
    private static readonly SolidColorBrush SyncedFg = CreateBrush("#006400");
    private static readonly SolidColorBrush PendingFg = CreateBrush("#804000");
    private static readonly SolidColorBrush ExcludedFg = CreateBrush("#505050");
    private static readonly SolidColorBrush ErrorFg = CreateBrush("#A00000");
    private static readonly SolidColorBrush MutedFg = CreateBrush("#606060");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is FileSyncStatus status
            ? status switch
            {
                FileSyncStatus.Synced => SyncedFg,
                FileSyncStatus.MissingInTarget or FileSyncStatus.OutOfSync => PendingFg,
                FileSyncStatus.Excluded => ExcludedFg,
                FileSyncStatus.Error => ErrorFg,
                _ => MutedFg
            }
            : MutedFg;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static SolidColorBrush CreateBrush(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }
}

public sealed class ProfileHealthToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Synced = CreateBrush("#008000");
    private static readonly SolidColorBrush Pending = CreateBrush("#C08000");
    private static readonly SolidColorBrush Syncing = CreateBrush("#0000CC");
    private static readonly SolidColorBrush Paused = CreateBrush("#808080");
    private static readonly SolidColorBrush Error = CreateBrush("#C00000");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is ProfileHealthState state
            ? state switch
            {
                ProfileHealthState.Synced => Synced,
                ProfileHealthState.Pending => Pending,
                ProfileHealthState.Syncing => Syncing,
                ProfileHealthState.Error => Error,
                _ => Paused
            }
            : Paused;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static SolidColorBrush CreateBrush(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }
}

public sealed class LogActionToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Copied = CreateBrush("#006400");
    private static readonly SolidColorBrush PulledBack = CreateBrush("#600080");
    private static readonly SolidColorBrush Deleted = CreateBrush("#804000");
    private static readonly SolidColorBrush Error = CreateBrush("#C00000");
    private static readonly SolidColorBrush Warning = CreateBrush("#A04000");
    private static readonly SolidColorBrush Info = CreateBrush("#000080");
    private static readonly SolidColorBrush Skipped = CreateBrush("#606060");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is SyncLogAction action
            ? action switch
            {
                SyncLogAction.Copied => Copied,
                SyncLogAction.PulledBack => PulledBack,
                SyncLogAction.Deleted => Deleted,
                SyncLogAction.Error => Error,
                SyncLogAction.Warning => Warning,
                SyncLogAction.Skipped => Skipped,
                _ => Info
            }
            : Info;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static SolidColorBrush CreateBrush(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }
}

public sealed class LogActionToLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is SyncLogAction action
            ? action switch
            {
                SyncLogAction.Copied => "同期",
                SyncLogAction.PulledBack => "逆反映",
                SyncLogAction.Deleted => "削除",
                SyncLogAction.Error => "エラー",
                SyncLogAction.Warning => "警告",
                SyncLogAction.Skipped => "スキップ",
                _ => "情報"
            }
            : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
