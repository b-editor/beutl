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
    public static readonly StyledProperty<FoldedGroup?> FoldProperty = AvaloniaProperty.Register<
        FoldedGroupMiniature,
        FoldedGroup?
    >(nameof(Fold));

    public static readonly StyledProperty<double> TopProperty = AvaloniaProperty.Register<FoldedGroupMiniature, double>(
        nameof(Top)
    );

    private const double StripeHeight = 3;
    private const double StripeDistance = 4;

    // Follows the colors of the elements while the stripes are on screen.
    private IDisposable? _colors;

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

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FoldProperty && _colors is not null)
            FollowColors();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FollowColors();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _colors?.Dispose();
        _colors = null;
    }

    private void FollowColors()
    {
        _colors?.Dispose();
        _colors = new CompositeDisposable(
            (Fold?.Stripes ?? []).Select(stripe =>
                stripe.Element.AccentColor.GetObservable().Skip(1).Subscribe(_ => InvalidateVisual())
            )
        );
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        foreach (FoldedStripe stripe in Fold?.Stripes ?? [])
        {
            var rect = new Rect(
                stripe.Start * Bounds.Width,
                Top + (stripe.Slot * StripeDistance),
                Math.Max(1, (stripe.End - stripe.Start) * Bounds.Width),
                StripeHeight
            );
            context.FillRectangle(new ImmutableSolidColorBrush(stripe.Element.AccentColor.Value.ToAvaColor()), rect, 1);
        }
    }
}
