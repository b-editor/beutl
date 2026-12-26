using Avalonia.Data.Converters;

namespace Beutl.Views.Dock;

// For the menu of a tab.
internal static class FloatingTabConverters
{
    // Whether the tab gets a window of its own if it floats, and does not have one already. Takes whether its pane is the only
    // one of a floating window, and how many tabs the pane has.
    public static FuncMultiValueConverter<object?, bool> CanFloatAway { get; } =
        new(static values => values is not [true, int tabs, ..] || tabs > 1);
}
