using Avalonia;
using Avalonia.Controls;

namespace Beutl.Controls.PropertyEditors;

// Holds a control that lies over the free room before the first number of a field, taking none of the field's layout. Where
// there is no such room, or while a number is edited, it is hidden.
internal sealed class FieldAccessory : Decorator
{
    private const double ButtonWidth = 20;
    private const double ButtonHeight = 22;
    // Between it and the number.
    private const double Gap = 5;

    private static readonly Size s_size = new(ButtonWidth, ButtonHeight);

    private FieldAccessory(Control content)
    {
        Child = content;
        ZIndex = 1;
        ClipToBounds = false;
    }

    // Null without content. The panel that gets it adds it to its logical and visual children, beside its own.
    internal static FieldAccessory? Hold(Control? content)
    {
        if (content is null) return null;

        // Another template of the same editor can still hold it.
        if (content.Parent is FieldAccessory other) other.Child = null;
        return new FieldAccessory(content);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Child?.Measure(s_size);
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(s_size));
        return finalSize;
    }

    // Whether it fits between start and the number at end.
    internal static bool Fits(double start, double end) => end - Gap - ButtonWidth >= start;

    internal static double Left(double end) => Math.Round(end - Gap - ButtonWidth);

    internal void Place(double end, double height, bool shows)
    {
        IsVisible = shows;
        if (shows) Arrange(new Rect(new Point(Left(end), Math.Round((height - ButtonHeight) / 2)), s_size));
    }
}
