using Microsoft.UI.Xaml;

namespace Spotlight.App.Converters;

/// <summary>
/// Static helpers for x:Bind function bindings. Used instead of an
/// <see cref="Microsoft.UI.Xaml.Data.IValueConverter"/> because this app's XAML
/// root is a <c>Window</c> (not a <c>FrameworkElement</c>), and the XAML compiler
/// cannot resolve a <c>{StaticResource}</c> converter lookup root on a Window.
/// Function bindings sidestep that limitation entirely.
/// </summary>
public static class VisibilityHelpers
{
    /// <summary>True -> Visible, false -> Collapsed.</summary>
    public static Visibility FromBool(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;
}
