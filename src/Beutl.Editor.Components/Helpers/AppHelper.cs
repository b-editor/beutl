using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Beutl.Api.Services;

namespace Beutl.Editor.Components.Helpers;

public static class AppHelper
{
    public static Func<ContextCommandManager?>? GetContextCommandManager { get; set; }

    // Test seam: the headless test app has no application lifetime to find the main window through.
    internal static TopLevel? OverrideTopLevel { get; set; }

    public static TopLevel? GetTopLevel()
    {
        return OverrideTopLevel
            ?? (Application.Current?.ApplicationLifetime) switch
            {
                IClassicDesktopStyleApplicationLifetime desktop => desktop.MainWindow,
                _ => null,
            };
    }

    // The window that visual is in, also when a popup shows it.
    internal static Window? FindWindow(Visual visual)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(visual);
        while (topLevel is PopupRoot popup)
            topLevel = popup.ParentTopLevel;

        return topLevel as Window;
    }
}
