using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>
/// Element-geometry trim operations on <see cref="Element"/>s: primarily writes
/// <see cref="Element.Start"/> / <see cref="Element.Length"/> / <see cref="Element.ZIndex"/>.
/// Each method owns a single history commit boundary for one user-visible operation. The
/// View handles per-pointer-frame preview via VM reactive properties; the service runs once
/// on drag release with the final values.
/// <para>
/// <see cref="Resize"/> writes the final (start, length, zIndex) per element in one
/// transaction. <see cref="Roll"/> and <see cref="Slide"/> are the roll / slide trim
/// modes, which adjust clip boundaries while preserving the total timeline length; they
/// additionally advance the trimmed neighbour's media offset so its content stays anchored
/// across the moving cut (see the shared primitives in <c>SlippableMedia</c>).
/// </para>
/// <para>
/// The pure media-offset shift (Slip) is <see cref="IElementSlipService"/>, which shares the
/// <c>SlippableMedia</c> primitives with Roll and Slide. The Timeline View gets both services
/// from <c>EditViewModel.GetService</c>.
/// </para>
/// </summary>
public interface IElementResizeService
{
    protected DecoderRegistry? Decoders => null;

    void Resize(Scene scene, IReadOnlyList<ElementResizeRequest> requests, bool ripple = false);

    /// <summary>
    /// Sets <paramref name="element"/>'s length to its media's original duration, floored to the
    /// scene's frame rate, keeping its start and layer. Without <paramref name="ripple"/>, the clip
    /// stops where the next clip on its layer starts. Returns <see langword="false"/> without a history
    /// entry when the element is locked or its media has no original duration.
    /// </summary>
    bool ResizeToOriginalDuration(Scene scene, Element element, bool ripple = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(element);
        return ResizeToOriginalDuration(scene, [element], ripple);
    }

    /// <summary>
    /// Sets the length of each of <paramref name="elements"/> to its own media's original duration, as
    /// <see cref="ResizeToOriginalDuration(Scene, Element, bool)"/> does for one element. Locked elements and
    /// elements whose media has no original duration are left as they are. The latest clip grows first, so
    /// with <paramref name="ripple"/> an earlier selected clip's growth moves the selected clips after it
    /// instead of growing over them. The default records one history entry per resized element; the
    /// editor's service records one for all of them. Returns <see langword="false"/> without a history
    /// entry when none of them can be resized.
    /// </summary>
    bool ResizeToOriginalDuration(Scene scene, IReadOnlyList<Element> elements, bool ripple = false)
    {
        bool resized = false;
        foreach (Element element in OrderForOriginalDuration(scene, elements))
        {
            if (CreateOriginalDurationRequest(scene, element, ripple, Decoders) is { } request)
            {
                Resize(scene, [request], ripple);
                resized = true;
            }
        }

        return resized;
    }

    // Latest first: growing a clip never moves the selected clips before it, and with ripple an earlier
    // clip's growth then shifts the later ones, which already have their new length.
    internal static Element[] OrderForOriginalDuration(Scene scene, IReadOnlyList<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        foreach (Element element in elements)
        {
            ArgumentNullException.ThrowIfNull(element, nameof(elements));
        }

        return [.. elements.Distinct().OrderByDescending(element => element.Start.Value)];
    }

    internal static ElementResizeRequest? CreateOriginalDurationRequest(
        Scene scene, Element element, bool ripple, DecoderRegistry? decoders)
    {
        if (scene.IsElementLocked(element)
            || SlippableMedia.GetOriginalDuration(element, decoders) is not { } originalDuration)
        {
            return null;
        }

        MediaTime duration = originalDuration.RoundToFrame(scene.GetFrameRate(), MidpointRounding.ToNegativeInfinity);
        if (!ripple && element.GetAfter(element.ZIndex.Value, element.Range.End) is { } after)
        {
            MediaTime delta = after.Start.Value - element.Start.Value;
            if (delta < duration)
            {
                duration = delta;
            }
        }

        return new ElementResizeRequest(element, element.Start.Value, duration, element.ZIndex.Value) { ClampToSource = true };
    }

    /// <summary>
    /// Roll: moves the cut of every front/back pair by one shared delta, clamped to every pair's window, keeping
    /// each back clip's content in place. Returns <see langword="false"/> without a commit when any pair is not
    /// adjacent on one layer of the scene, is locked or repeats an element, or when the delta clamps to zero.
    /// </summary>
    bool Roll(Scene scene, IReadOnlyList<ElementTrimPair> pairs, MediaTime delta);

    /// <summary>
    /// Slide: moves the middle clips of every lane by one shared delta, clamped to every lane, growing the front and
    /// shrinking the back with its content kept in place. Returns <see langword="false"/> without a commit when any
    /// lane is not a contiguous chain on one layer of the scene, has a locked or repeated element, or the delta
    /// clamps to zero.
    /// </summary>
    bool Slide(Scene scene, IReadOnlyList<ElementSlideLane> lanes, MediaTime delta);
}

public readonly record struct ElementResizeRequest(
    Element Element,
    MediaTime NewStart,
    MediaTime NewLength,
    int ZIndex)
{
    // Commands requesting an original source length must retain media limits
    // even when ordinary edge resizing is allowed to extend beyond the source.
    public bool ClampToSource { get; init; }
}

/// <summary>
/// One rolled cut: <see cref="Front"/> ends exactly where <see cref="Back"/> starts, on
/// the same layer.
/// </summary>
public readonly record struct ElementTrimPair(Element Front, Element Back);

/// <summary>
/// One slid lane: a contiguous run of <see cref="Middles"/> (ordered by Start) with the
/// adjacent <see cref="Front"/> before and <see cref="Back"/> after, all on the same layer.
/// </summary>
public readonly record struct ElementSlideLane(Element Front, IReadOnlyList<Element> Middles, Element Back);
