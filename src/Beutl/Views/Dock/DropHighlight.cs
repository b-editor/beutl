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
    private static readonly TimeSpan s_fade = TimeSpan.FromMilliseconds(120);

    private readonly MotionFrames _frames;
    private PaneEdges _edges;
    private Rect? _goal;
    private bool _isFading;

    public DropHighlight()
    {
        _frames = new MotionFrames(this, Step);
        IsHitTestVisible = false;
        Opacity = 0;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Child?.Measure(availableSize);
        return default;
    }

    // Comes after the zones in the template, which have their places by now.
    protected override Size ArrangeOverride(Size finalSize)
    {
        DropZone? zone = (TemplatedParent as DockTargetBase)?.GetVisualDescendants()
            .OfType<DropZone>()
            .FirstOrDefault(zone => zone is { Opacity: > 0, IsEffectivelyVisible: true });
        Rect? goal = zone is not null && this.GetVisualParent() is { } parent && zone.TranslatePoint(default, parent) is { } at
            ? new Rect(at, zone.Bounds.Size)
            : null;
        if (goal != _goal)
        {
            // One that is out of sight starts at the new place.
            bool isSeen = Opacity > 0 && (_goal is not null || _isFading);
            if (goal is { } next && !(isSeen && UiMotion.CanMove(this)))
                _edges = PaneEdges.At(next);
            _goal = goal;
            FadeTo(goal is null ? 0 : 1);
        }

        if (_goal is { } place && !_edges.IsAt(place)) _frames.Start();
        Child?.Arrange(_edges.ToPixels(LayoutHelper.GetLayoutScale(this)));
        return finalSize;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Opacity > 0) LeaveBehind();
        UiMotion.Cancel(this);
        _frames.Stop();
        Opacity = 0;
        _isFading = false;
        _goal = null;
    }

    private void FadeTo(double opacity)
    {
        double from = Opacity;
        _isFading = true;
        UiMotion.Run(this, s_fade, progress => Opacity = from + ((opacity - from) * progress), () => _isFading = false);
    }

    // Dock takes its target away at once. A picture of the highlight fades out in its place.
    private void LeaveBehind()
    {
        if (Child is not Border { Background: { } fill } border
            || TemplatedParent is not Visual target
            || AdornerLayer.GetAdornedElement(target) is not { } pane
            || TopLevel.GetTopLevel(pane) is not { } topLevel
            || OverlayLayer.GetOverlayLayer(pane) is not { } layer
            || pane.TranslatePoint(_edges.Rect.Position, topLevel) is not { } at)
        {
            return;
        }

        var last = new Border
        {
            Background = fill,
            Opacity = Opacity * border.Opacity,
            Width = _edges.Rect.Width,
            Height = _edges.Rect.Height,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(last, at.X);
        Canvas.SetTop(last, at.Y);
        layer.Children.Add(last);
        UiMotion.FadeOut(last, UiMotion.Normal, () => layer.Children.Remove(last));
    }

    private bool Step(TimeSpan elapsed)
    {
        InvalidateArrange();
        return _goal is not { } goal || _edges.Step(goal, elapsed);
    }
}
