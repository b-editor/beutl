using Avalonia;
using Avalonia.Controls;

namespace Beutl.Controls;

// Goes along with the height of its child over a moment where the child changes it at once, as a text that gets another line
// does: what is below glides, and the line shows as the gap opens. A new width, which lays the child out anew, is taken at
// once.
public sealed partial class SmoothHeight : HeightMotionHost
{
    private double _width = double.NaN;

    // The edge at which the child stays while its height and the host's differ.
    [GeneratedStyledProperty(DefaultValue = Dock.Top)]
    public partial Dock Anchor { get; set; }

    // Whether the host also takes its time to grow. Off for a text that is typed in, which would be cut off for a moment.
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool Grows { get; set; }

    // Whether the first content is there at once. On for content that comes a moment after the child is laid out, such as
    // Markdown that another thread parses: where it starts is not a change.
    [GeneratedStyledProperty]
    public partial bool TakesFirstAtOnce { get; set; }

    private protected override bool KeepsEnd => Anchor == Dock.Bottom;

    private protected override void OnLeft()
    {
        base.OnLeft();
        // The child may change out of sight, for which the host jumps when it comes back.
        _width = double.NaN;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size natural = MeasureChild(availableSize);
        bool moves =
            _width == availableSize.Width
            && Motion.CanMove
            && (Grows || natural.Height <= Motion.Value)
            && (Motion.Value > 0 || !TakesFirstAtOnce);
        _width = availableSize.Width;
        return natural.WithHeight(moves ? Motion.MoveTo(natural.Height) : Motion.SetTo(natural.Height));
    }
}
