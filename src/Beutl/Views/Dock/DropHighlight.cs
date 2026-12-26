using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Beutl.Controls;
using Dock.Avalonia.Controls;

namespace Beutl.Views.Dock;

// One of the places in a pane that a dragged tab can go to. Dock shows the one it would go to by its opacity. It draws
// nothing itself: the highlight goes there.
internal sealed class DropZone : Panel
{
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OpacityProperty)
            (TemplatedParent as DockTargetBase)?.FindDescendantOfType<DropHighlight>()?.InvalidateArrange();
    }
}

// Shows where a dragged tab would go. It fades in at the first zone, glides on to the next, and fades out where it was when
// there is none, or as the tab is dropped and the pane opens there.
internal sealed class DropHighlight : Decorator
{
    // How long it stays without a zone, by the time of its frames: on the way from one pane to the next, the
    // pointer can be over no zone for a moment.
    private static readonly TimeSpan s_linger = TimeSpan.FromMilliseconds(50) * MotionFrames.Pace;

    public static readonly StyledProperty<bool> IsOutrankedProperty = AvaloniaProperty.Register<DropHighlight, bool>(
        nameof(IsOutranked)
    );

    private readonly MotionFrames _frames;
    private PaneEdges _edges;

    // The zone it is at, or goes to. Null once it goes out of sight.
    private Rect? _goal;

    // How long it has been without one. Null while there is a zone.
    private TimeSpan? _strayed;
    private bool _isFading;

    static DropHighlight() => AffectsArrange<DropHighlight>(IsOutrankedProperty);

    public DropHighlight()
    {
        _frames = new MotionFrames(this, Step);
        IsHitTestVisible = false;
        Opacity = 0;
    }

    // Whether the tab would go to a zone of another target, although the pointer is in one of this target too.
    public bool IsOutranked
    {
        get => GetValue(IsOutrankedProperty);
        set => SetValue(IsOutrankedProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Child?.Measure(availableSize);
        return default;
    }

    // Comes after the zones in the template, which have their places by now.
    protected override Size ArrangeOverride(Size finalSize)
    {
        DropZone? zone = IsOutranked
            ? null
            : (TemplatedParent as DockTargetBase)
                ?.GetVisualDescendants()
                .OfType<DropZone>()
                .FirstOrDefault(zone => zone is { Opacity: > 0, IsEffectivelyVisible: true });
        Rect? goal =
            zone is not null && this.GetVisualParent() is { } parent && zone.TranslatePoint(default, parent) is { } at
                ? new Rect(at, zone.Bounds.Size)
                : null;
        if (goal is { } next)
        {
            _strayed = null;
            // One that is out of sight starts at the new place.
            bool isSeen = Opacity > 0 && (_goal is not null || _isFading);
            if (next != _goal && !(isSeen && UiMotion.CanMove(this)))
                _edges = PaneEdges.At(next);
            if (_goal is null)
                FadeTo(1);
            _goal = next;
        }
        else if (IsOutranked && _goal is not null)
        {
            // The other target shows its own at once.
            Leave();
        }
        else if (_goal is not null)
        {
            _strayed ??= TimeSpan.Zero;
        }

        if (_strayed is not null || (_goal is { } place && !_edges.IsAt(place)))
            _frames.Start();
        Child?.Arrange(_edges.ToPixels(LayoutHelper.GetLayoutScale(this)));
        return finalSize;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Opacity > 0)
            LeaveBehind();
        UiMotion.Cancel(this);
        _frames.Stop();
        Opacity = 0;
        _isFading = false;
        _goal = null;
        _strayed = null;
    }

    private void Leave()
    {
        _strayed = null;
        _goal = null;
        FadeTo(0);
    }

    private void FadeTo(double opacity)
    {
        double from = Opacity;
        _isFading = true;
        UiMotion.Run(
            this,
            UiMotion.Fast,
            progress => Opacity = from + ((opacity - from) * progress),
            () => _isFading = false
        );
    }

    // Dock takes its target away at once. A picture of the highlight fades out in its place.
    private void LeaveBehind()
    {
        if (
            Child is not Border { Background: { } fill } border
            || TemplatedParent is not Visual target
            || AdornerLayer.GetAdornedElement(target) is not { } pane
            || TopLevel.GetTopLevel(pane) is not { } topLevel
            || OverlayLayer.GetOverlayLayer(pane) is not { } layer
            || pane.TranslatePoint(border.Bounds.Position, topLevel) is not { } at
        )
        {
            return;
        }

        var last = new Border
        {
            Background = fill,
            BorderBrush = border.BorderBrush,
            BorderThickness = border.BorderThickness,
            CornerRadius = border.CornerRadius,
            Opacity = Opacity,
            Width = border.Bounds.Width,
            Height = border.Bounds.Height,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(last, at.X);
        Canvas.SetTop(last, at.Y);
        layer.Children.Add(last);
        UiMotion.FadeOut(last, UiMotion.Fast, () => layer.Children.Remove(last));
    }

    private bool Step(TimeSpan elapsed)
    {
        InvalidateArrange();
        _strayed += elapsed;
        if (_strayed >= s_linger)
            Leave();

        return (_goal is not { } goal || _edges.Step(goal, elapsed)) && _strayed is null;
    }
}
