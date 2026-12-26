using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;

namespace Beutl.Controls;

// Layout for the header and its accessory in the OptionsDisplayItem template: the accessory comes right after the
// header, on the header's first line. The header takes the width the accessory leaves, so a header that fills its line
// wraps instead of pushing the accessory to a line of its own.
public sealed class OptionsDisplayItemHeaderPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children is not [{ } header, { } accessory])
            return base.MeasureOverride(availableSize);

        accessory.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        double reserved = accessory.DesiredSize.Width;
        header.Measure(new Size(Math.Max(0, availableSize.Width - reserved), availableSize.Height));
        return new Size(
            header.DesiredSize.Width + reserved,
            Math.Max(header.DesiredSize.Height, accessory.DesiredSize.Height)
        );
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children is not [{ } header, { } accessory])
            return base.ArrangeOverride(finalSize);

        header.Arrange(new Rect(0, 0, header.DesiredSize.Width, finalSize.Height));
        // An accessory lower than a line of text is centered on the first one.
        double line = Math.Max(FirstLineHeight(header), accessory.DesiredSize.Height);
        accessory.Arrange(
            new Rect(
                header.DesiredSize.Width,
                (line - accessory.DesiredSize.Height) / 2,
                accessory.DesiredSize.Width,
                accessory.DesiredSize.Height
            )
        );
        return finalSize;
    }

    // The height of the header's first line of text, or of the whole header when it is not plain text.
    private static double FirstLineHeight(Control header) =>
        header is ContentPresenter { Child: TextBlock { TextLayout.TextLines: [{ } first, ..] } }
            ? first.Height
            : header.DesiredSize.Height;
}
