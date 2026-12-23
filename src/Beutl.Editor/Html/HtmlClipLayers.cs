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

/// <summary>What a reading of its file has done to a clip that has an element in the scene.</summary>
internal enum HtmlClipReading
{
    /// <summary>It is where it was, and plays when it did.</summary>
    Same,

    /// <summary>It plays at another time.</summary>
    Retimed,

    /// <summary>It is new, or the file has changed its lane or its <c>z-index</c>.</summary>
    Relayered,

    /// <summary>It stays on its layer whatever the file says: it is locked, or a person has just put it there.</summary>
    Held,
}

/// <summary>A clip that has an element in the scene, as the layering sees it when its file is read again.</summary>
/// <param name="Clip">The clip, with the time of its element.</param>
/// <param name="Layer">The layer that its element is on, counted from the page's.</param>
/// <param name="IsSound">Whether it is a sound, which needs a layer of its own but is neither above nor below a picture.</param>
/// <param name="Reading">What this reading of the file has done to it.</param>
internal readonly record struct HtmlPlacedClip(HtmlClipLayerInput Clip, int Layer, bool IsSound, HtmlClipReading Reading);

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

    /// <summary>Puts the clip that is painted under another before it.</summary>
    public static readonly Comparer<HtmlClipLayerInput> PaintOrder = Comparer<HtmlClipLayerInput>.Create(
        (a, b) => (a.ZIndex ?? 0, a.Order, a.SubOrder).CompareTo((b.ZIndex ?? 0, b.Order, b.SubOrder)));

    public static IReadOnlyDictionary<string, int> Assign(IEnumerable<HtmlClipLayerInput> clips) => Assign(clips, []);

    // As above, with the clips that stay on the layer that they are on, which the others go around. A lane does not put a clip over one of
    // them that is painted over it.
    private static Dictionary<string, int> Assign(IEnumerable<HtmlClipLayerInput> clips, Dictionary<string, int> held)
    {
        ArgumentNullException.ThrowIfNull(clips);
        HtmlClipLayerInput[] ordered = [.. clips.Order(PaintOrder)];
        var layers = new Dictionary<string, int>(StringComparer.Ordinal);
        var placed = new List<(HtmlClipLayerInput Clip, int Layer)>(ordered.Length);
        HtmlClipLayerInput[] staying = [.. ordered.Where(clip => held.ContainsKey(clip.Key))];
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

            if (!held.TryGetValue(clip.Key, out int chosen))
            {
                // A lane is a row the timeline draws; one above what a timeline shows is the last, and the layers in between are not walked.
                int preferred = clip.TrackIndex is { } track ? Math.Max(BaseLayer + 1, Math.Min(track, MaxLane) + 1) : BaseLayer + 1;
                int ceiling = staying
                    .Where(other => PaintOrder.Compare(other, clip) > 0 && Overlaps(clip, other))
                    .Select(other => held[other.Key] - 1)
                    .DefaultIfEmpty(preferred)
                    .Min();
                chosen = Math.Max(floor, Math.Min(preferred, ceiling));
                while (staying.Any(other => held[other.Key] == chosen && Overlaps(clip, other)))
                {
                    chosen++;
                }
            }

            layers[clip.Key] = chosen;
            placed.Add((clip, chosen));
        }

        return layers;
    }

    /// <summary>
    /// The clips that move after their file was read again, with the layers that <see cref="Assign(IEnumerable{HtmlClipLayerInput})"/>
    /// gives them, counted from the page's.
    /// </summary>
    /// <remarks>
    /// A clip whose lane or <c>z-index</c> the file has changed goes where the file puts it. Any other clip stays on its layer, also where
    /// the file would put it on another one now, unless it is in the way: it plays with a clip that has moved, or at a new time, and shares
    /// the layer of the other or is on the wrong side of it. A sound makes no other clip move: it goes to the next layer that is free.
    /// </remarks>
    public static IReadOnlyDictionary<string, int> Rearrange(IReadOnlyList<HtmlPlacedClip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        var moved = new Dictionary<string, int>(StringComparer.Ordinal);
        if (clips.All(c => c.Reading is HtmlClipReading.Same or HtmlClipReading.Held))
        {
            return moved;
        }

        Dictionary<string, int> layers = clips.ToDictionary(c => c.Clip.Key, c => c.Layer, StringComparer.Ordinal);
        Dictionary<string, int> assigned = Assign(
            clips.Select(c => c.Clip),
            clips.Where(c => c.Reading == HtmlClipReading.Held).ToDictionary(c => c.Clip.Key, c => c.Layer, StringComparer.Ordinal));
        var queue = new Queue<HtmlPlacedClip>();

        void Move(HtmlPlacedClip clip)
        {
            layers[clip.Clip.Key] = moved[clip.Clip.Key] = assigned[clip.Clip.Key];
            queue.Enqueue(clip);
        }

        bool Clash(HtmlPlacedClip a, HtmlPlacedClip b)
        {
            if (a.Clip.Key == b.Clip.Key || !Overlaps(a.Clip, b.Clip))
            {
                return false;
            }

            int side = layers[a.Clip.Key].CompareTo(layers[b.Clip.Key]);
            return side == 0 || (!a.IsSound && !b.IsSound && side > 0 != PaintOrder.Compare(a.Clip, b.Clip) > 0);
        }

        HtmlPlacedClip[] pictures = [.. clips.Where(c => !c.IsSound)];
        HtmlPlacedClip[] heldSounds = [.. clips.Where(c => c.IsSound && c.Reading == HtmlClipReading.Held)];
        foreach (HtmlPlacedClip clip in pictures.Where(c => c.Reading == HtmlClipReading.Relayered))
        {
            Move(clip);
        }

        foreach (HtmlPlacedClip clip in pictures.Where(c => c.Reading == HtmlClipReading.Retimed))
        {
            if (pictures.Concat(heldSounds).Any(other => Clash(clip, other)))
            {
                Move(clip);
            }
        }

        // Each clip that moves can be in the way of others, which go where the file puts them as well.
        while (queue.TryDequeue(out HtmlPlacedClip clip))
        {
            foreach (HtmlPlacedClip other in pictures)
            {
                if (other.Reading != HtmlClipReading.Held && !moved.ContainsKey(other.Clip.Key) && Clash(clip, other))
                {
                    Move(other);
                }
            }
        }

        foreach (HtmlPlacedClip sound in clips.Where(c => c.IsSound && c.Reading != HtmlClipReading.Held))
        {
            string key = sound.Clip.Key;
            if (sound.Reading == HtmlClipReading.Relayered)
            {
                layers[key] = moved[key] = assigned[key];
            }

            while (clips.Any(other => Clash(sound, other)))
            {
                moved[key] = ++layers[key];
            }
        }

        return moved;
    }

    /// <summary>
    /// Whether two clips play at the same time for longer than a millisecond. Times are written with six decimals, so clips that touch can
    /// overlap by under a microsecond.
    /// </summary>
    public static bool Overlaps(HtmlClipLayerInput a, HtmlClipLayerInput b) => Overlaps(a.Start, a.End, b.Start, b.End);

    /// <summary>As the other overload, for two times in seconds.</summary>
    public static bool Overlaps(double startA, double endA, double startB, double endB)
        => Math.Min(endA, endB) - Math.Max(startA, startB) > 0.001;
}
