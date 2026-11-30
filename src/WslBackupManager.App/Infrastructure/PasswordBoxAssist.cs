using System.Windows;
using System.Windows.Controls;

namespace WslBackupManager.App.Infrastructure;

/// <summary>
/// Lets a <see cref="PasswordBox"/> bind to a view model property (<c>assist:PasswordBoxAssist.Password="{Binding Password}"</c>),
/// which WPF's own control doesn't allow. The text is only ever in memory; nothing here stores it.
/// </summary>
public static class PasswordBoxAssist
{
    public static readonly DependencyProperty PasswordProperty = DependencyProperty.RegisterAttached(
        "Password", typeof(string), typeof(PasswordBoxAssist),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnPasswordChanged));

    private static readonly DependencyProperty AttachedProperty = DependencyProperty.RegisterAttached(
        "Attached", typeof(bool), typeof(PasswordBoxAssist), new PropertyMetadata(false));

    public static string GetPassword(DependencyObject element) => (string)element.GetValue(PasswordProperty);

    public static void SetPassword(DependencyObject element, string value) => element.SetValue(PasswordProperty, value);

    private static void OnPasswordChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not PasswordBox box)
            return;
        if (!(bool)box.GetValue(AttachedProperty))
        {
            box.PasswordChanged += (_, _) => SetPassword(box, box.Password);
            box.SetValue(AttachedProperty, true);
        }
        var text = e.NewValue as string ?? "";
        if (box.Password != text)
            box.Password = text;
    }
}
