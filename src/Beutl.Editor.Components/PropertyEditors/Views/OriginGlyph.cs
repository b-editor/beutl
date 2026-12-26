using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using RelativePoint = Beutl.Graphics.RelativePoint;
using RelativeUnit = Beutl.Graphics.RelativeUnit;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The nine places an object can turn about, with the one it does in the accent color.
internal sealed partial class OriginGlyph : Control
{
    static OriginGlyph()
    {
        AffectsRender<OriginGlyph>(ForegroundProperty, AccentProperty, OriginProperty);
    }

    [GeneratedStyledProperty]
    public partial IBrush? Foreground { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? Accent { get; set; }

    [GeneratedStyledProperty]
    public partial RelativePoint Origin { get; set; }

    // The column and row, from 0 to 2, of an origin on one of the nine places, or null for any other.
    public static (int Column, int Row)? FindPlace(RelativePoint origin) =>
        origin.Unit == RelativeUnit.Relative && Place(origin.Point.X) is { } column && Place(origin.Point.Y) is { } row
            ? (column, row)
            : null;

    public override void Render(DrawingContext context)
    {
        (int, int)? place = FindPlace(Origin);
        double step = (Math.Min(Bounds.Width, Bounds.Height) - 4) / 2;
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
            {
                bool isOrigin = place == (column, row);
                double radius = isOrigin ? 2 : 1.25;
                context.DrawEllipse(
                    isOrigin ? Accent : Foreground,
                    null,
                    new Point(2 + column * step, 2 + row * step),
                    radius,
                    radius
                );
            }
        }
    }

    private static int? Place(float value) =>
        value switch
        {
            0 => 0,
            0.5f => 1,
            1 => 2,
            _ => null,
        };
}
