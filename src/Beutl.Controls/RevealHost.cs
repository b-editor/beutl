using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;

namespace Beutl.Controls;

// Opens a gap for its child and closes it again, in place of showing and hiding the child: the child slides in from an
// edge as the gap opens, so it and what is laid out next to it move together on every frame, and they move back together
// as it closes. Nothing is drawn over anything else on the way, and no hole is left where the child was.
//
// Open, it goes along with the child's height at once.
public sealed partial class RevealHost : HeightMotionHost
{
    // Whether the host has been laid out. What it starts with shows at once.
    private bool _laidOut;

    // Whether it has opened or closed in view since it was laid out.
    private bool _turned;

    private double _childHeight;

    static RevealHost()
    {
        ChildProperty.Changed.AddClassHandler<RevealHost>((host, _) => host.UpdateChild());
    }

    [GeneratedStyledProperty]
    public partial bool IsOpen { get; set; }

    // The side the child comes in from: Top for one that pushes down what is below it, Bottom for one that pushes up what
    // is above it.
    [GeneratedStyledProperty(DefaultValue = Dock.Top)]
    public partial Dock From { get; set; }

    // Builds the child when the host opens, for one that costs something while nobody sees it. It goes when the host has
    // closed.
    [GeneratedStyledProperty]
    public partial ITemplate<Control?>? ChildTemplate { get; set; }

    private protected override bool KeepsBottom => From == Dock.Top;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsOpenProperty)
        {
            // Out of sight there is nothing to see on the way.
            _turned = _laidOut && Motion.CanMove;
            UpdateChild();
            InvalidateMeasure();
        }
        else if (change.Property == ChildTemplateProperty)
        {
            UpdateChild();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        bool moves = _turned || (IsMoving && Motion.CanMove);
        _laidOut = true;
        if (!IsOpen && !moves) return default(Size).WithHeight(Motion.SetTo(0));

        Size natural = MeasureChild(availableSize);
        // A child that changes as the host turns, as a list that a row goes out of does, is not held to its old height.
        if (moves && _childHeight > 0 && _childHeight != natural.Height)
            Motion.Rescale(natural.Height / _childHeight);
        _childHeight = natural.Height;
        double target = IsOpen ? natural.Height : 0;
        Size size = natural.WithHeight(moves ? Motion.MoveTo(target) : Motion.SetTo(target));
        _turned = false;
        // Opened and closed again before it was laid out.
        if (!IsOpen && !IsMoving) UpdateChild();
        return size;
    }

    private protected override void OnArrived() => UpdateChild();

    // A closed child takes no focus and is not read out.
    private void UpdateChild()
    {
        bool shows = IsOpen || IsMoving || _turned;
        if (ChildTemplate is { } template)
        {
            if (shows)
                Child ??= template.Build();
            else
                Child = null;
        }
        else if (Child is { } child)
        {
            child.IsVisible = shows;
        }
    }
}
