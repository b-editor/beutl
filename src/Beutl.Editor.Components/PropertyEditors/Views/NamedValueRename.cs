using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The popup that renames what a field stands for.
internal static class NamedValueRename
{
    public static void Show(INamedValueCommands commands, Control anchor, bool selectsName = false)
    {
        var flyout = new RenameFlyout(selectsName) { Text = commands.Name };
        flyout.Confirmed += (_, text) => commands.Rename(text);
        flyout.ShowAt(anchor);
    }

    // A double click on the name of a field, not on its value, opens it.
    public static void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as TextBlock ?? (e.Source as Control)?.FindAncestorOfType<TextBlock>()) is not { Name: "PART_HeaderTextBlock" } name
            || name.FindAncestorOfType<PropertyEditor>()?.DataContext is not PropertyEditorViewModel field
            || PropertyEditorMenu.NamedValueCommandsOf(field) is not { CanRename: true } commands)
        {
            return;
        }

        Show(commands, name);
        e.Handled = true;
    }
}
