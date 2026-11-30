using CommunityToolkit.Mvvm.ComponentModel;

namespace WslBackupManager.App.ViewModels;

/// <summary>
/// A page in the navigation rail. To add one: derive from this, add a matching
/// <c>Views/XxxView.xaml</c> (found by name), and list it in <see cref="MainViewModel"/>'s Pages.
/// </summary>
public abstract class PageViewModel(string title, string glyph) : ObservableObject
{
    public string Title { get; } = title;

    /// <summary>A Segoe Fluent Icons code point.</summary>
    public string Glyph { get; } = glyph;

    /// <summary>Footer pages sit at the bottom of the rail, like Settings in Windows 11 apps.</summary>
    public virtual bool IsFooter => false;

    public virtual Task OnNavigatedToAsync() => Task.CompletedTask;

    /// <summary>An operation started or finished: re-evaluate which commands are available.</summary>
    public virtual void OnOperationStateChanged()
    {
    }
}
