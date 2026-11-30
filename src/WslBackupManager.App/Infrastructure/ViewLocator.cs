using System.Windows;
using System.Windows.Controls;

namespace WslBackupManager.App.Infrastructure;

/// <summary>
/// Picks a view for a view model by naming convention: <c>ViewModels.FooViewModel</c> → <c>Views.FooView</c>
/// (and <c>ViewModels.Dialogs.BarDialogViewModel</c> → <c>Views.Dialogs.BarDialogView</c>), so a new page
/// or dialog needs no registration anywhere.
/// </summary>
public sealed class ViewLocator : DataTemplateSelector
{
    private static readonly Dictionary<Type, DataTemplate> Templates = [];

    public override DataTemplate? SelectTemplate(object? item, DependencyObject container)
    {
        if (item is null)
            return null;
        var type = item.GetType();
        if (!Templates.TryGetValue(type, out var template))
        {
            template = new DataTemplate(type) { VisualTree = new FrameworkElementFactory(ViewTypeFor(type)) };
            template.Seal();
            Templates[type] = template;
        }
        return template;
    }

    public static Type ViewTypeFor(Type viewModelType)
    {
        var name = viewModelType.FullName ?? "";
        if (!name.EndsWith("ViewModel", StringComparison.Ordinal))
            throw new InvalidOperationException($"{viewModelType.Name} doesn't follow the *ViewModel naming convention.");
        var viewName = name.Replace(".ViewModels.", ".Views.", StringComparison.Ordinal)[..^"Model".Length];
        return viewModelType.Assembly.GetType(viewName)
            ?? throw new InvalidOperationException($"There's no view named {viewName} for {viewModelType.Name}.");
    }
}
