namespace Beutl.Editor.Html;

/// <summary>A clip as the layering sees it: when it plays, where it paints, and the lane its markup asks for.</summary>
/// <param name="Key">What names the clip in the result.</param>
/// <param name="Start">The start in seconds.</param>
/// <param name="End">The end in seconds.</param>
/// <param name="ZIndex">The <c>z-index</c> of the clip; null counts as 0, which is what <c>auto</c> paints like.</param>
/// <param name="Order">The place of the clip in the document, which decides between clips of one <c>z-index</c>.</param>
/// <param name="TrackIndex">The lane the clip asks for with <c>data-track-index</c>.</param>
/// <param name="SubOrder">Puts a clip that belongs to another right after it: the sound of a video, after the picture.</param>
internal readonly record struct HtmlClipLayerInput(
    string Key, double Start, double End, int? ZIndex, int Order, int? TrackIndex, int SubOrder = 0);

/// <summary>
/// Gives the clips of a composition the layers of a timeline so that its picture is the page's: a clip that paints above another
/// while they play together is on a layer above it, and the lane that a clip asks for is its layer where that allows.
/// </summary>
/// <remarks>
/// <para>
/// HyperFrames' <c>data-track-index</c> is a lane that the editor draws and does not decide what is in front; the
/// <c>z-index</c> and the place in the document do. Layer 0 is for the page itself, so a clip's layer is at least 1, and the lane
/// <c>n</c> is layer <c>n + 1</c>. A clip whose lane is below what the paint order needs is raised to it, and clips that do not
/// play together stay where their lanes put them, so scenes one after another are one row.
/// </para>
/// </remarks>
internal static class HtmlClipLayers
{
    /// <summary>The layer of the page itself, under every clip.</summary>
    public const int BaseLayer = 0;

    /// <summary>The highest lane that a clip's <c>data-track-index</c> is taken to ask for.</summary>
    public const int MaxLane = 99;

    public static IReadOnlyDictionary<string, int> Assign(IEnumerable<HtmlClipLayerInput> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        HtmlClipLayerInput[] ordered = [.. clips
            .OrderBy(c => c.ZIndex ?? 0)
            .ThenBy(c => c.Order)
            .ThenBy(c => c.SubOrder)];
        var layers = new Dictionary<string, int>(StringComparer.Ordinal);
        var placed = new List<(HtmlClipLayerInput Clip, int Layer)>(ordered.Length);
        foreach (HtmlClipLayerInput clip in ordered)
        {
            int floor = BaseLayer + 1;
            foreach ((HtmlClipLayerInput other, int layer) in placed)
            {
                if (Overlaps(clip, other))
                {
                    floor = Math.Max(floor, layer + 1);
                }
            }

            // A lane is a row the timeline draws; one above what a timeline shows is the last, and the layers in between are not walked.
            int preferred = clip.TrackIndex is { } track ? Math.Max(BaseLayer + 1, Math.Min(track, MaxLane) + 1) : BaseLayer + 1;
            int chosen = Math.Max(floor, preferred);
            layers[clip.Key] = chosen;
            placed.Add((clip, chosen));
        }

        return layers;
    }

    /// <summary>
    /// Whether two clips play at the same time for longer than a millisecond. Times are written with six decimals, so clips that touch can
    /// overlap by under a microsecond.
    /// </summary>
    public static bool Overlaps(HtmlClipLayerInput a, HtmlClipLayerInput b)
        => Math.Min(a.End, b.End) - Math.Max(a.Start, b.Start) > 0.001;
}
