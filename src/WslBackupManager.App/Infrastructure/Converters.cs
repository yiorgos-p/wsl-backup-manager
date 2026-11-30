using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace WslBackupManager.App.Infrastructure;

/// <summary>
/// Visible when the value is "something": true, a non-empty string, a non-empty collection, a non-zero
/// number or any other non-null object. <see cref="Invert"/> flips it.
/// </summary>
public sealed class VisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        IsSomething(value) != Invert ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static bool IsSomething(object? value) => value switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        int i => i != 0,
        long l => l != 0,
        ICollection c => c.Count > 0,
        _ => true,
    };
}

/// <summary>Docks footer pages (Settings) at the bottom of the navigation rail.</summary>
public sealed class FooterDockConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Dock.Bottom : Dock.Top;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
