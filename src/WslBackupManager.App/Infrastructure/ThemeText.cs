using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace WslBackupManager.App.Infrastructure;

/// <summary>
/// The Fluent theme's grey text (the captions and explanations under options) is too pale on white in light mode. In light mode the
/// app puts darker greys over the theme's two grey text brushes; in dark mode (which reads well) it takes them away again, so the
/// theme's own show.
/// </summary>
internal static class ThemeText
{
    private static readonly string[] Keys = ["TextFillColorSecondaryBrush", "TextFillColorTertiaryBrush"];
    private static bool _watching;

    /// <summary>Sets the text brushes for the theme the window is shown in now, and keeps them right when Windows' theme changes.</summary>
    public static void Start()
    {
        Apply();
        if (_watching)
            return;
        _watching = true;
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
                Application.Current?.Dispatcher.InvokeAsync(Apply);
        };
    }

    /// <summary>Works out light or dark (the app's ThemeMode, or Windows' setting when it follows the system) and sets the brushes.</summary>
    public static void Apply()
    {
        var app = Application.Current;
        if (app is null)
            return;
        var dark = app.ThemeMode == ThemeMode.Dark || (app.ThemeMode != ThemeMode.Light && !SystemUsesLightTheme());
        if (dark)
        {
            foreach (var key in Keys)
                app.Resources.Remove(key);
            return;
        }
        app.Resources[Keys[0]] = Frozen(0xB3); // 70% black: about 8:1 on white (the theme's is about 6:1, and looks pale at this size)
        app.Resources[Keys[1]] = Frozen(0x9A); // 60% black: about 5.7:1 (the theme's is 3.4:1)
    }

    private static SolidColorBrush Frozen(byte alpha)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
        brush.Freeze();
        return brush;
    }

    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int value || value != 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }
}
