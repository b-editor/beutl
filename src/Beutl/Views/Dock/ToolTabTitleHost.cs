using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Beutl.Views.Dock;

/// <summary>
/// Holds a tool tab's title and fades the end of it out under the close button that comes in over it.
/// </summary>
/// <remarks>
/// The fade goes on this control rather than on the title: a TextBlock's mask is laid out against the glyph extents, so
/// it would drift with the title's length instead of staying anchored to the tab's right edge. A brush transition on the
/// mask itself would switch it halfway, as there is none to start from.
/// </remarks>
internal sealed partial class ToolTabTitleHost : Border
{
    // From the right edge: where the title is gone, at the close button's left edge, and where it is whole again.
    private const double GoneAt = 20;
    private const double WholeAt = 46;

    // Points in pixels count from the left edge, so the gradient is mirrored about its center to count from the right.
    private static readonly ImmutableTransform s_mirror = new(Matrix.CreateScale(-1, 1));

    // How much of EndFade the fade itself takes. The rest is a wait at the far end, which only the way back begins with.
    private const double FadeShare = 0.6;

    /// <summary>
    /// Gets or sets how far the end of the title has faded out, from 0 to 1. It is gone at 0.6 already: animated to 1 it
    /// goes at once, and animated back it only comes after the title has had the time to dim.
    /// </summary>
    /// <remarks>
    /// The title is at its brightest while its tab is hovered. An end that came back as the pointer leaves would flash
    /// brighter than it rests.
    /// </remarks>
    [GeneratedStyledProperty]
    public partial double EndFade { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EndFadeProperty)
            OpacityMask = CreateMask(Math.Clamp(change.GetNewValue<double>() / FadeShare, 0, 1));
    }

    private static ImmutableLinearGradientBrush? CreateMask(double fade)
    {
        // A mask draws the title through a layer of its own, so a whole title has none.
        if (fade <= 0)
            return null;

        ImmutableGradientStop[] stops =
        [
            new(0, Color.FromArgb((byte)Math.Round(255 * (1 - fade)), 0, 0, 0)),
            new(1, Colors.Black),
        ];
        return new ImmutableLinearGradientBrush(
            stops,
            transform: s_mirror,
            transformOrigin: RelativePoint.Center,
            startPoint: new RelativePoint(GoneAt, 0, RelativeUnit.Absolute),
            endPoint: new RelativePoint(WholeAt, 0, RelativeUnit.Absolute)
        );
    }
}
