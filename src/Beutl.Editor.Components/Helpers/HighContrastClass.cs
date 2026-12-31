using Avalonia.Controls;
using FluentAvalonia.Styling;

namespace Beutl.Editor.Components.Helpers;

// Gives a control the class highContrast while it shows the high contrast theme, for the styles that draw it otherwise there.
internal static class HighContrastClass
{
    public static void Follow(Control control)
    {
        Update(control);
        control.ActualThemeVariantChanged += static (sender, _) => Update((Control)sender!);
    }

    private static void Update(Control control)
        => control.Classes.Set("highContrast", control.ActualThemeVariant == FluentAvaloniaTheme.HighContrastTheme);
}
