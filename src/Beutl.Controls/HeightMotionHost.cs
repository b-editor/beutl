using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Beutl.Controls;

// A decorator whose height moves to what its child needs, or to nothing, in place of jumping there. The child is laid out at
// its own height all the way and shows as far as the host is open, so what is next to the host moves with it on every frame.
public abstract class HeightMotionHost : Decorator
{
    private readonly HeightMotion _height;

    static HeightMotionHost()
    {
        ClipToBoundsProperty.OverrideDefaultValue<HeightMotionHost>(true);
    }

    private protected HeightMotionHost()
    {
        _height = new HeightMotion(this, OnArrived);
    }

    // Whether the height is on its way.
    public bool IsMoving => _height.IsMoving;

    private protected HeightMotion Motion => _height;

    // Whether the child keeps its bottom edge at the host's while they differ in height, rather than its top edge.
    private protected abstract bool KeepsBottom { get; }

    // The height has arrived.
    private protected virtual void OnArrived()
    {
    }

    // The host has gone out of its window.
    private protected virtual void OnLeft()
    {
        if (!IsMoving) return;

        _height.Stop();
        InvalidateMeasure();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // Given another parent, it goes on there.
        Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(this) is null) OnLeft();
        });
    }

    private protected Size MeasureChild(Size availableSize)
        => LayoutHelper.MeasureChild(Child, availableSize.WithHeight(double.PositiveInfinity), Padding);

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is { } child)
        {
            double height = child.DesiredSize.Height + Padding.Top + Padding.Bottom;
            // At rest the child takes what it is given, as in any decorator.
            if (!IsMoving) height = Math.Max(height, finalSize.Height);
            double top = KeepsBottom ? finalSize.Height - height : 0;
            child.Arrange(new Rect(0, top, finalSize.Width, height).Deflate(Padding));
        }

        return finalSize;
    }
}
