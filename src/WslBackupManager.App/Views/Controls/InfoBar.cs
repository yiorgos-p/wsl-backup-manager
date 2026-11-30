using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WslBackupManager.App.ViewModels;

namespace WslBackupManager.App.Views.Controls;

/// <summary>
/// A Windows 11-style inline message (info, success, warning, error) with an optional close button and
/// extra content underneath. Its look lives in Resources/Styles.xaml.
/// </summary>
public sealed class InfoBar : ContentControl
{
    public static readonly DependencyProperty SeverityProperty =
        DependencyProperty.Register(nameof(Severity), typeof(MessageSeverity), typeof(InfoBar), new PropertyMetadata(MessageSeverity.Info));

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(InfoBar), new PropertyMetadata(null));

    public static readonly DependencyProperty MessageProperty =
        DependencyProperty.Register(nameof(Message), typeof(string), typeof(InfoBar), new PropertyMetadata(null));

    public static readonly DependencyProperty CloseCommandProperty =
        DependencyProperty.Register(nameof(CloseCommand), typeof(ICommand), typeof(InfoBar), new PropertyMetadata(null));

    static InfoBar() => DefaultStyleKeyProperty.OverrideMetadata(typeof(InfoBar), new FrameworkPropertyMetadata(typeof(InfoBar)));

    public MessageSeverity Severity
    {
        get => (MessageSeverity)GetValue(SeverityProperty);
        set => SetValue(SeverityProperty, value);
    }

    public string? Title
    {
        get => (string?)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Message
    {
        get => (string?)GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    /// <summary>When set, a close (X) button appears and runs this.</summary>
    public ICommand? CloseCommand
    {
        get => (ICommand?)GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }
}

/// <summary>A Segoe Fluent Icons glyph followed by a caption, for button content.</summary>
public sealed class IconLabel : Control
{
    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(IconLabel), new PropertyMetadata(""));

    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(IconLabel), new PropertyMetadata(""));

    static IconLabel()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(IconLabel), new FrameworkPropertyMetadata(typeof(IconLabel)));
        FocusableProperty.OverrideMetadata(typeof(IconLabel), new FrameworkPropertyMetadata(false));
    }

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }
}
