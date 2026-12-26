using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Beutl.ViewModels;

namespace Beutl.Views;

internal static class CommandWindowView
{
    // The view that the commands of a window are attached to, MainView in the main window, for an overlay of that window such
    // as the command palette. It can have the focus, so that a key still reaches the commands when nothing in it does.
    public static Control? Find(Visual overlay) =>
        overlay
            .GetVisualAncestors()
            .OfType<Control>()
            .FirstOrDefault(view => view is { Focusable: true, DataContext: ICommandWindow });

    // Whether control is in a window with other commands than these, or in one that belongs to such a window, as a floating tool
    // does. Avalonia keeps one focus for the whole app, so the control with the focus can be.
    public static bool IsInAnotherWindow(Visual control, WindowCommands? commands)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(control);
        while (topLevel is not null)
        {
            if (topLevel.DataContext is ICommandWindow window)
                return window.Commands != commands;

            topLevel = topLevel is PopupRoot popup ? popup.ParentTopLevel : (topLevel as WindowBase)?.Owner;
        }

        return false;
    }
}
