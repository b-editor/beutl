using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Beutl.Controls;

// The choices of a segmented switch, over the fill of the one that is taken, or tabs with a line under the selected one. When
// another is taken, the fill slides there and takes its width. The first child is the fill or the line, whose margin and
// alignment say where it is in the choice, and the second presents the choices.
internal sealed class SlidingFillPanel : Panel
{
    private readonly MotionFrames _frames;
    private SelectingItemsControl? _switch;
    private Control? _taken;
    private Rect _place;

    // How far the edges of the fill still are from those of the choice.
    private MotionSpring _left;
    private MotionSpring _right;

    public SlidingFillPanel()
    {
        _frames = new MotionFrames(this, Step);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _switch = TemplatedParent as SelectingItemsControl;
        _switch?.SelectionChanged += OnSelectionChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _switch?.SelectionChanged -= OnSelectionChanged;
        _switch = null;
        _frames.Stop();
        Take(null, default, slides: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children is not [var fill, var choices]) return base.ArrangeOverride(finalSize);

        choices.Arrange(new Rect(finalSize));
        Control? taken = _switch is { SelectedIndex: >= 0 and var index } ? _switch.ContainerFromIndex(index) : null;
        Rect place = taken?.TranslatePoint(default, this) is { } at ? new Rect(at, taken.Bounds.Size) : default;
        // The first one has its fill at once.
        if (taken != _taken) Take(taken, place, slides: _taken is not null && taken is not null && UiMotion.CanMove(this));

        _place = place;
        double left = place.Left + _left.Value;
        fill.Arrange(new Rect(left, place.Top, Math.Max(0, place.Right + _right.Value - left), place.Height));
        return finalSize;
    }

    // Sends the fill to another choice from where it is, or puts it there.
    private void Take(Control? taken, Rect place, bool slides)
    {
        _taken?.PropertyChanged -= OnTakenPropertyChanged;
        _taken = taken;
        _taken?.PropertyChanged += OnTakenPropertyChanged;
        if (slides)
        {
            _left.Set(_place.Left + _left.Value - place.Left, _left.Velocity);
            _right.Set(_place.Right + _right.Value - place.Right, _right.Velocity);
            _frames.Start();
        }
        else
        {
            _left.Set(0);
            _right.Set(0);
        }
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e) => InvalidateArrange();

    // The choices can share out their width anew without this panel being laid out.
    private void OnTakenPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty) InvalidateArrange();
    }

    private bool Step(TimeSpan elapsed)
    {
        bool isThere = _left.Step(0, elapsed) & _right.Step(0, elapsed);
        if (!UiMotion.CanMove(this))
        {
            _left.Set(0);
            _right.Set(0);
            isThere = true;
        }

        InvalidateArrange();
        return isThere;
    }
}
