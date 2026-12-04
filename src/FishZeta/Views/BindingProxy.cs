using System.Windows;

namespace FishZeta.Views;

/// <summary>
/// Freezable proxy exposing a Window's DataContext inside DataTemplates and ItemsPanelTemplates
/// in O(1) without walking the visual tree via RelativeSource AncestorType.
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
