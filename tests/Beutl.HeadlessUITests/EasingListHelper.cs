using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// Uses the list of easings as a click does.
internal static class EasingListHelper
{
    // The button names and draws the easing, and opens the list.
    public static Button PickerButton(EasingEditor editor)
        => editor.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PART_PickerButton");

    public static EasingPicker Open(EasingEditor editor)
    {
        Click(PickerButton(editor));
        HeadlessTestHelpers.Render(3);
        return editor.OpenPicker!;
    }

    // As a press beside it does.
    public static void Close(EasingEditor editor)
    {
        editor.OpenPicker!.FindLogicalAncestorOfType<Popup>()!.IsOpen = false;
        HeadlessTestHelpers.Settle();
    }

    public static EasingPicker PickerOf(Func<Flyout?> find)
    {
        HeadlessTestHelpers.Render(3);
        Flyout? list = find();
        Assert.That(list?.IsOpen, Is.True);
        return (EasingPicker)list!.Content!;
    }

    public static TabStrip Ways(EasingPicker picker)
        => picker.GetVisualDescendants().OfType<TabStrip>().Single(strip => strip.Name == "PART_Ways");

    // Null for the ones without a family.
    public static void ChooseWay(EasingPicker picker, EasingWay? way)
    {
        Ways(picker).SelectedIndex = way is { } taken ? (int)taken + 1 : 0;
        HeadlessTestHelpers.Settle();
    }

    public static RadioButton[] Kinds(EasingPicker picker)
        => [.. picker.GetVisualDescendants().OfType<RadioButton>().Where(kind => kind.Tag is EasingItem)];

    public static string? ChosenKind(EasingPicker picker)
        => Kinds(picker).SingleOrDefault(kind => kind.IsChecked == true) is { } kind ? AutomationProperties.GetName(kind) : null;

    public static void ChooseKind(EasingPicker picker, Type type)
    {
        Click(Kinds(picker).Single(kind => ((EasingItem)kind.Tag!).Type == type));
        HeadlessTestHelpers.Settle();
    }

    public static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
