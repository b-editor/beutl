using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;

namespace Beutl.Controls;

// Opens a gap for its child and closes it again, in place of showing and hiding the child: the child slides in from an
// edge as the gap opens, so it and what is laid out next to it move together on every frame, and they move back together
// as it closes. Nothing is drawn over anything else on the way, and no hole is left where the child was.
//
// Open, it goes along with the child's height at once.
//
// From the left or the right it opens its width, for a child that comes in beside something.
public sealed partial class RevealHost : HeightMotionHost
{
    // Whether the host has been laid out. What it starts with shows at once.
    private bool _laidOut;

    // Whether it has opened or closed in view since it was laid out.
    private bool _turned;

    private double _childLength;

    static RevealHost()
    {
        ChildProperty.Changed.AddClassHandler<RevealHost>((host, _) => host.UpdateChild());
    }

    [GeneratedStyledProperty]
    public partial bool IsOpen { get; set; }

    // The side the child comes in from: Top for one that pushes down what is below it, Bottom for one that pushes up what
    // is above it, Left and Right likewise for what is beside it.
    [GeneratedStyledProperty(DefaultValue = Dock.Top)]
    public partial Dock From { get; set; }

    // How many times as fast as others it opens and closes, for one that is to keep step with something brisker beside it.
    [GeneratedStyledProperty(DefaultValue = 1d)]
    public partial double Pace { get; set; }

    // Builds the child when the host opens, for one that costs something while nobody sees it. It goes when the host has
    // closed.
    [GeneratedStyledProperty]
    public partial ITemplate<Control?>? ChildTemplate { get; set; }

    private protected override bool KeepsEnd => From is Dock.Top or Dock.Left;

    private protected override bool IsSideways => From is Dock.Left or Dock.Right;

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
        else if (change.Property == PaceProperty)
        {
            Motion.Pace = Pace;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        bool moves = _turned || (IsMoving && Motion.CanMove);
        _laidOut = true;
        if (!IsOpen && !moves)
        {
            Motion.SetTo(0);
            return default;
        }

        Size natural = MeasureChild(availableSize);
        double length = IsSideways ? natural.Width : natural.Height;
        // A child that changes as the host turns, as a list that a row goes out of does, is not held to its old height.
        if (moves && _childLength > 0 && _childLength != length)
            Motion.Rescale(length / _childLength);
        _childLength = length;
        double target = IsOpen ? length : 0;
        double taken = moves ? Motion.MoveTo(target) : Motion.SetTo(target);
        Size size = IsSideways ? natural.WithWidth(taken) : natural.WithHeight(taken);
        _turned = false;
        // Opened and closed again before it was laid out.
        if (!IsOpen && !IsMoving)
            UpdateChild();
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
