using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

internal static class FileBrowserTestHelpers
{
    public static FileEntryControl FindEntry(this Visual view, FileSystemItemViewModel item)
        => view.GetVisualDescendants().OfType<FileEntryControl>()
            .Single(entry => entry.IsEffectivelyVisible && ReferenceEquals(entry.Item, item));

    // Opens the menu of an entry with the right button.
    public static FAMenuFlyout OpenMenu(this FileBrowserTabView view, FileEntryControl entry)
    {
        var window = (Window)TopLevel.GetTopLevel(view)!;
        Point point = entry.TranslatePoint(new Point(entry.Bounds.Width / 2, entry.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        HeadlessTestHelpers.Render(3);
        Assert.That(view.OpenedMenu?.IsOpen, Is.True, "The menu of the file did not open.");
        return view.OpenedMenu!;
    }
}
