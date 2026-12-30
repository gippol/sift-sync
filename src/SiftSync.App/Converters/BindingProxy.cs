using System.Windows;

namespace SiftSync.App.Converters;

/// <summary>
/// Freezable data-context proxy so detached visual trees (such as ContextMenu and nested submenus)
/// can reliably bind to view-model commands without traversing visual ancestors.
/// </summary>
public sealed class BindingProxy : Freezable
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(
        nameof(Data),
        typeof(object),
        typeof(BindingProxy),
        new UIPropertyMetadata(null));

    public object? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    protected override Freezable CreateInstanceCore() => new BindingProxy();
}
