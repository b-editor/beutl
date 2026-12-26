using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.TimelineTab.Views;

// The name of an element on its parts beside a folded group. It starts at the group, on a plate of the element's color, or stands
// behind a part that is too short for it.
internal sealed class FoldedTailNames : Control
{
    private const double FontSize = 11;
    private const double PlateHeight = 12;
    private const double PlatePadding = 5;
    private const double Gap = 3;

    // The pixel above the element and its border.
    private const double PlateTop = 2;

    private IDisposable? _changes;

    public FoldedTailNames()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _changes?.Dispose();
        _changes = DataContext is ElementViewModel viewModel
            ? viewModel
                .ShownTail.CombineLatest(
                    viewModel.Width,
                    viewModel.BorderMargin,
                    viewModel.Name,
                    viewModel.Color,
                    (_, _, _, _, _) => 0
                )
                .Subscribe(_ => InvalidateVisual())
            : null;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (DataContext is not ElementViewModel { ShownTail.Value: { } tail } viewModel)
            return;

        double left = viewModel.BorderMargin.Value.Left;
        double width = viewModel.Width.Value;
        foreach ((double start, double end) in tail.Parts)
        {
            FormattedText text = CreateText(viewModel.Label, new ImmutableSolidColorBrush(viewModel.TextColor.Value));
            double plateWidth = text.Width + (2 * PlatePadding);
            double from = left + (start * width);
            double to = left + (end * width);
            bool fits = plateWidth + 4 <= to - from;
            double x = start == 0 ? (fits ? to - plateWidth : from - Gap - plateWidth) : (fits ? from : to + Gap);
            if (fits)
                context.FillRectangle(
                    new ImmutableSolidColorBrush(viewModel.Color.Value),
                    new Rect(x, PlateTop, plateWidth, PlateHeight)
                );
            else
                text = CreateText(viewModel.Label, GetTextBrush());

            context.DrawText(text, new Point(x + PlatePadding, PlateTop + ((PlateHeight - text.Height) / 2)));
        }
    }

    private IBrush GetTextBrush() =>
        this.TryFindResource("TextFillColorPrimaryBrush", ActualThemeVariant, out object? found)
        && found is IBrush brush
            ? brush
            : Brushes.White;

    private FormattedText CreateText(string text, IBrush brush) =>
        new(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(GetValue(TextElement.FontFamilyProperty)),
            FontSize,
            brush
        );
}
