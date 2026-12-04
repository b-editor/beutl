using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Beutl.ViewModels;

namespace Beutl.Views;

internal static class CommandWindowView
{
    // The view that the commands of a window are attached to, MainView in the main window, for an overlay of that window such
    // as the command palette. It can have the focus, so that a key still reaches the commands when nothing in it does.
    public static Control? Find(Visual overlay)
        => overlay.GetVisualAncestors().OfType<Control>()
            .FirstOrDefault(view => view is { Focusable: true, DataContext: ICommandWindow });
}
