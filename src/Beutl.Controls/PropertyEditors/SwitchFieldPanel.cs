using Avalonia;
using Avalonia.Controls;

namespace Beutl.Controls.PropertyEditors;

// A field whose value is a switch with words on it: its box, its name, the switch and the menu. Where there is no room for the
// switch beside the name, it is in a line of its own below, as the text of a field for text is.
internal sealed class SwitchFieldPanel : Panel
{
    // The name starts and the menu ends inside the line around the box, on which the switch has its own.
    private const double Border = 1;
    // How far below the line of the name the other one starts.
    private const double SecondLine = 28;
    // What each word gets beside the name on top of the least that the switch leaves it, so that the last one ends where the
    // values of the other fields do.
    private const double WordRoom = 14;

    private bool _hasTwoLines;

    static SwitchFieldPanel() => AffectsMeasure<SwitchFieldPanel>(PropertyFieldPanel.GripWidthProperty);

    private double NameStart => Border + PropertyFieldPanel.GetGripWidth(this);

    private double SwitchTop => _hasTwoLines ? SecondLine : 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children is not [var box, var name, ItemsControl words, var menu]) return default;

        Size unbounded = availableSize.WithWidth(double.PositiveInfinity);
        name.Measure(unbounded);
        words.Measure(unbounded);
        menu.Measure(unbounded);
        double needed = NameStart + name.DesiredSize.Width + WidthBesideName(words) + MenuRoom(menu);
        _hasTwoLines = needed > availableSize.Width;
        if (_hasTwoLines)
        {
            name.Measure(availableSize.WithWidth(NameRoom(availableSize.Width, menu)));
            words.Measure(availableSize);
        }

        box.Measure(availableSize);
        double height = Math.Max(box.DesiredSize.Height, Math.Max(words.DesiredSize.Height, menu.DesiredSize.Height));
        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : needed, SwitchTop + height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children is not [var box, var name, ItemsControl words, var menu]) return finalSize;

        box.Arrange(new Rect(finalSize));
        double height = finalSize.Height - SwitchTop;
        name.Arrange(new Rect(NameStart, 0, Math.Min(name.DesiredSize.Width, NameRoom(finalSize.Width, menu)), height));
        double end = finalSize.Width - MenuRoom(menu);
        menu.Arrange(new Rect(end, 0, menu.DesiredSize.Width, height));
        words.Arrange(_hasTwoLines
            ? new Rect(0, SwitchTop, finalSize.Width, height)
            : new Rect(end - WidthBesideName(words), 0, WidthBesideName(words), height));
        return finalSize;
    }

    private double NameRoom(double width, Control menu) => Math.Max(width - NameStart - MenuRoom(menu), 0);

    private static double MenuRoom(Control menu) => menu.DesiredSize.Width > 0 ? menu.DesiredSize.Width + Border : 0;

    private static double WidthBesideName(ItemsControl words) => words.DesiredSize.Width + words.ItemCount * WordRoom;
}
