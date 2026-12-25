using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Controls;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.TimelineTab.Views;

// The content of a folded group inside its bar: a stripe for each element in its color, where the element is in time.
internal sealed class FoldedGroupMiniature : Control
{
    public static readonly StyledProperty<FoldedGroup?> FoldProperty
        = AvaloniaProperty.Register<FoldedGroupMiniature, FoldedGroup?>(nameof(Fold));

    public static readonly StyledProperty<double> TopProperty
        = AvaloniaProperty.Register<FoldedGroupMiniature, double>(nameof(Top));

    private const double StripeHeight = 3;
    private const double StripeDistance = 4;

    static FoldedGroupMiniature() => AffectsRender<FoldedGroupMiniature>(FoldProperty, TopProperty);

    public FoldedGroup? Fold
    {
        get => GetValue(FoldProperty);
        set => SetValue(FoldProperty, value);
    }

    // Where the first line of stripes goes.
    public double Top
    {
        get => GetValue(TopProperty);
        set => SetValue(TopProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        foreach (FoldedStripe stripe in Fold?.Stripes ?? [])
        {
            var rect = new Rect(
                stripe.Start * Bounds.Width, Top + (stripe.Slot * StripeDistance),
                Math.Max(1, (stripe.End - stripe.Start) * Bounds.Width), StripeHeight);
            context.FillRectangle(new ImmutableSolidColorBrush(stripe.Element.AccentColor.Value.ToAvaColor()), rect, 1);
        }
    }
}
