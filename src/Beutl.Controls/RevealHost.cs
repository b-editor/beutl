using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Beutl.Controls;

// Opens a gap for its child and closes it again, in place of showing and hiding the child: the child slides in from an
// edge as the gap opens, so it and what is laid out next to it move together on every frame, and they move back together
// as it closes. Nothing is drawn over anything else on the way, and no hole is left where the child was.
public sealed partial class RevealHost : Decorator
{
    // How much of the child's height the gap is open by, from 0 to 1.
    private double _progress;

    static RevealHost()
    {
        ClipToBoundsProperty.OverrideDefaultValue<RevealHost>(true);
        ChildProperty.Changed.AddClassHandler<RevealHost>((host, _) => host.UpdateChildVisibility());
    }

    [GeneratedStyledProperty]
    public partial bool IsOpen { get; set; }

    // The side the child comes in from: Top for one that pushes down what is below it, Bottom for one that pushes up what
    // is above it.
    [GeneratedStyledProperty(DefaultValue = Dock.Top)]
    public partial Dock From { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsOpenProperty)
            Animate(change.GetNewValue<bool>());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // The frames stop with the window, perhaps halfway.
        UiMotion.Cancel(this);
        SetProgress(IsOpen ? 1 : 0);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_progress <= 0) return default;

        Size natural = LayoutHelper.MeasureChild(Child, availableSize.WithHeight(double.PositiveInfinity), Padding);
        return natural.WithHeight(natural.Height * _progress);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is { } child)
        {
            double height = Math.Max(child.DesiredSize.Height + Padding.Top + Padding.Bottom, finalSize.Height);
            double top = From == Dock.Top ? finalSize.Height - height : 0;
            child.Arrange(new Rect(0, top, finalSize.Width, height).Deflate(Padding));
        }

        return finalSize;
    }

    private void Animate(bool open)
    {
        double from = _progress;
        double to = open ? 1 : 0;
        // Out of sight there is nothing to see on the way.
        UiMotion.Run(this, IsEffectivelyVisible ? UiMotion.Slow : TimeSpan.Zero,
            progress => SetProgress(from + ((to - from) * progress)));
        UpdateChildVisibility();
    }

    private void SetProgress(double progress)
    {
        _progress = progress;
        UpdateChildVisibility();
        InvalidateMeasure();
    }

    // A closed child takes no focus and is not read out.
    private void UpdateChildVisibility()
    {
        if (Child is { } child) child.IsVisible = IsOpen || _progress > 0;
    }
}
