using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.TimelineTab.Views;

// The name of an element with the marks before it, at the start of the element. While the element begins before the part of
// the timeline in view, the name stays at the edge of that part. Over pictures or a waveform it is a tag in the element's
// color, no wider than the name, which leaves most of the element to them. It leaves the pointer to what it covers.
internal sealed class ElementNameHost : Decorator, ICustomHitTest
{
    public static readonly StyledProperty<IBrush?> TagBrushProperty =
        AvaloniaProperty.Register<ElementNameHost, IBrush?>(nameof(TagBrush));

    public static readonly StyledProperty<bool> ShowsWholeNameProperty =
        AvaloniaProperty.Register<ElementNameHost, bool>(nameof(ShowsWholeName));

    public static readonly StyledProperty<bool> IsStretchedProperty =
        AvaloniaProperty.Register<ElementNameHost, bool>(nameof(IsStretched));

    public static readonly StyledProperty<double> ViewLeftProperty =
        AvaloniaProperty.Register<ElementNameHost, double>(nameof(ViewLeft));

    internal const double TagHeight = 21;

    private const double MaxTagShare = 0.62;
    private const double MaxTagWidth = 200;

    // The room that a box to type a name in keeps where little of the element is in view.
    private const double MinStretchedWidth = 120;

    private Rect _tag;

    static ElementNameHost()
    {
        AffectsMeasure<ElementNameHost>(TagBrushProperty, ShowsWholeNameProperty, IsStretchedProperty);
        AffectsArrange<ElementNameHost>(ViewLeftProperty);
        AffectsRender<ElementNameHost>(TagBrushProperty);
    }

    // What the tag is filled with, or null where the name stands on the element itself.
    public IBrush? TagBrush
    {
        get => GetValue(TagBrushProperty);
        set => SetValue(TagBrushProperty, value);
    }

    // Whether the tag grows to the whole name, as it does under the pointer.
    public bool ShowsWholeName
    {
        get => GetValue(ShowsWholeNameProperty);
        set => SetValue(ShowsWholeNameProperty, value);
    }

    // Whether the name takes the rest of the element, as while it is typed.
    public bool IsStretched
    {
        get => GetValue(IsStretchedProperty);
        set => SetValue(IsStretchedProperty, value);
    }

    // Where the part of the timeline in view begins, from the start of the element; 0 while the start is in view.
    public double ViewLeft
    {
        get => GetValue(ViewLeftProperty);
        set => SetValue(ViewLeftProperty, value);
    }

    // The tag as it is drawn, or empty.
    internal Rect TagBounds => TagBrush is null ? default : _tag;

    private double GetRoom(double width)
        => TagBrush is null || IsStretched || ShowsWholeName ? width : Math.Min(width * MaxTagShare, MaxTagWidth);

    bool ICustomHitTest.HitTest(Point point) => false;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child) return default;

        child.Measure(availableSize.WithWidth(GetRoom(availableSize.Width)));
        return child.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not { } child) return finalSize;

        double width = Math.Min(IsStretched ? MinStretchedWidth : child.DesiredSize.Width, GetRoom(finalSize.Width));
        if (TagBrush is not null && !IsStretched && finalSize.Width < ElementViewModel.MinimumTagWidth - 2) width = 0;
        double x = Math.Clamp(ViewLeft, 0, Math.Max(0, finalSize.Width - width));
        if (IsStretched) width = finalSize.Width - x;
        child.Arrange(new Rect(x, 0, width, finalSize.Height));

        var tag = new Rect(x, 0, width, Math.Min(TagHeight, finalSize.Height));
        if (_tag != tag)
        {
            _tag = tag;
            InvalidateVisual();
        }

        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (TagBrush is not { } brush || _tag.Width <= 0) return;

        // It follows the element's corners at its start. On a row that is higher than it, it hangs from the top.
        double start = _tag.X > 0 ? 0 : 3;
        CornerRadius corners = Bounds.Height > TagHeight + 1 ? new(start, 0, 4, 0) : new(start, 0, 0, start);
        context.DrawRectangle(brush, null, new RoundedRect(_tag, corners));
    }
}
