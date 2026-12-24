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
    // How long it stays without a zone, by the time of its frames: from the mark of one zone to that of the next, the pointer
    // is over neither for a moment.
    private static readonly TimeSpan s_linger = TimeSpan.FromMilliseconds(50) * MotionFrames.Pace;

    private readonly MotionFrames _frames;
    private PaneEdges _edges;

    // The zone it is at, or goes to. Null once it goes out of sight.
    private Rect? _goal;

    // How long it has been without one. Null while there is a zone.
    private TimeSpan? _strayed;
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
        if (goal is { } next)
        {
            _strayed = null;
            // One that is out of sight starts at the new place.
            bool isSeen = Opacity > 0 && (_goal is not null || _isFading);
            if (next != _goal && !(isSeen && UiMotion.CanMove(this))) _edges = PaneEdges.At(next);
            if (_goal is null) FadeTo(1);
            _goal = next;
        }
        else if (_goal is not null)
        {
            _strayed ??= TimeSpan.Zero;
        }

        if (_strayed is not null || (_goal is { } place && !_edges.IsAt(place))) _frames.Start();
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
        _strayed = null;
    }

    private void FadeTo(double opacity)
    {
        double from = Opacity;
        _isFading = true;
        UiMotion.Run(this, UiMotion.Fast, progress => Opacity = from + ((opacity - from) * progress), () => _isFading = false);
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
        UiMotion.FadeOut(last, UiMotion.Fast, () => layer.Children.Remove(last));
    }

    private bool Step(TimeSpan elapsed)
    {
        InvalidateArrange();
        _strayed += elapsed;
        if (_strayed >= s_linger)
        {
            _strayed = null;
            _goal = null;
            FadeTo(0);
        }

        return (_goal is not { } goal || _edges.Step(goal, elapsed)) && _strayed is null;
    }
}
