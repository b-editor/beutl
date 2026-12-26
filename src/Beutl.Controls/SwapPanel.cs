using Avalonia;
using Avalonia.Controls;

namespace Beutl.Controls;

// Children that take each other's place, such as a text box and a card that asks something. The one that comes in fades in
// over the one that goes, which stays under it until then, so nothing behind them shows through. The panel goes from the
// height of one to that of the other, and gives both the height on the way, so that a card keeps its edges.
public sealed partial class SwapPanel : Panel
{
    private readonly HeightMotion _height;
    private Control? _current;
    private bool _laidOut;
    private bool _swapped;

    static SwapPanel()
    {
        AffectsParentMeasure<SwapPanel>(IsCurrentProperty);
    }

    public SwapPanel()
    {
        _height = new HeightMotion(this);
        ClipToBounds = true;
    }

    // Whether the child is the one that shows.
    [GeneratedAttachedProperty]
    public static partial bool GetIsCurrent(Control control);

    // Whether the one that goes fades out as the other comes in, for children that show what is behind them: the one that
    // goes would be seen through the other until it is gone.
    [GeneratedStyledProperty]
    public partial bool CrossFades { get; set; }

    // What the child that shows is about. The panel also takes its time for another one in the same child, and goes along
    // with whatever else changes in it at once.
    [GeneratedStyledProperty]
    public partial object? Subject { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SubjectProperty)
            return;

        _swapped = true;
        InvalidateMeasure();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _height.Stop();
        _laidOut = false;
        HideOthers();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.FirstOrDefault(GetIsCurrent) is { } current && current != _current)
            Swap(current);

        Size constraint = availableSize.WithHeight(double.PositiveInfinity);
        foreach (Control child in Children)
            child.Measure(constraint);

        Size natural = _current?.DesiredSize ?? default;
        bool moves = _laidOut && _height.CanMove && (_swapped || _height.IsMoving);
        _laidOut = true;
        return natural.WithHeight(moves ? _height.MoveTo(natural.Height) : _height.SetTo(natural.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Only now: a child whose template changes is measured once more with the new one.
        _swapped = false;
        return base.ArrangeOverride(finalSize);
    }

    private void Swap(Control current)
    {
        Control? last = _current;
        bool fades = last is not null && _laidOut && _height.CanMove;
        _current = current;
        _swapped = true;
        // A second click should not press what the first one made go.
        foreach (Control child in Children)
            child.IsHitTestVisible = child == current;

        if (fades && CrossFades)
        {
            if (!current.IsVisible)
                current.Opacity = 0;
            current.IsVisible = true;
            Fade(current, 1);
            // Another may have started to leave since, which goes on by itself.
            UiMotion.FadeOut(last!, UiMotion.Normal, () => Hide(last!));
            return;
        }

        // One that comes back before the other has covered it is there again as that one goes.
        if (fades && current.IsVisible && last!.Opacity < 1)
        {
            Fade(last, 0);
            // It may not have been there whole itself.
            if (current.Opacity < 1)
                Fade(current, 1);
            return;
        }

        foreach (Control child in Children)
            child.ZIndex =
                child == current ? 2
                : child == last ? 1
                : 0;
        // It may be on its way out of sight still.
        if (!current.IsVisible)
            current.Opacity = 0;
        current.IsVisible = true;
        if (fades)
        {
            // The end of its own fade would hide the others too early.
            UiMotion.Cancel(last!);
            Fade(current, 1);
            return;
        }

        UiMotion.Cancel(current);
        current.Opacity = 1;
        HideOthers();
    }

    private void Fade(Control child, double to)
    {
        double from = child.Opacity;
        UiMotion.Run(child, UiMotion.Normal, progress => child.Opacity = from + ((to - from) * progress), HideOthers);
    }

    private void HideOthers()
    {
        foreach (Control child in Children)
        {
            if (child != _current)
                Hide(child);
        }
    }

    private static void Hide(Control child)
    {
        UiMotion.Cancel(child);
        child.IsVisible = false;
        child.Opacity = 1;
    }
}
