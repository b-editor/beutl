using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Models;

/// <summary>
/// The part of a scene that an export renders: from the frame of the scene's rate nearest its start, where the preview
/// begins (<see cref="PlaybackRange"/>), to the end of the scene.
/// </summary>
/// <remarks>
/// A start can lie between two frames, as shuttle playback leaves the playhead, and frames counted from there would show
/// each cut one frame late.
/// </remarks>
internal static class ExportRange
{
    public static TimeRange From(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return From(scene, PartOf(scene));
    }

    // As it was chosen: all of the scene, or the part that this copy is exported for.
    public static TimeRange PartOf(Scene scene) => scene.ExportedPart ?? new TimeRange(scene.Start.Value, scene.Duration.Value);

    public static TimeRange From(Scene scene, TimeRange range)
    {
        ArgumentNullException.ThrowIfNull(scene);

        // The scene's own rate, as the preview's: an export at another rate still begins on the same picture.
        Rational rate = scene.GetFrameRate();
        MediaTime start = range.Start;
        MediaTime duration = range.Duration;
        PlaybackRange preview = PlaybackRange.From(start, start, duration, rate);

        // A scene shorter than a frame can have none left after rounding, and then keeps the frame it has.
        if (preview.EndFrame <= preview.StartFrame)
            return range;

        MediaTime first = MediaTime.FromFrames(preview.StartFrame, rate);
        return new TimeRange(first, start + duration - first);
    }

    /// <summary>
    /// The number of frames that an export of <paramref name="range"/>, which <see cref="From(Scene, TimeRange)"/> gave for
    /// <paramref name="scene"/>, renders at <paramref name="rate"/>.
    /// </summary>
    public static long FrameCount(Scene scene, TimeRange range, Rational rate)
    {
        // At the scene's rate these are the preview's frames, so they are counted as it counts them, by the frame at each
        // end. Where a frame is not a whole number of flicks, as at 59 fps, the length between the ends can round an end
        // halfway between two frames the other way, and lose the last frame or add one.
        if (rate == scene.GetFrameRate())
        {
            PlaybackRange preview = PlaybackRange.From(range.Start, range.Start, range.Duration, rate);
            if (preview.EndFrame > preview.StartFrame)
                return preview.EndFrame - preview.StartFrame;
        }

        // At another rate, and for a scene without a frame of the preview's, the length gives the count.
        return FrameProviderImpl.ToFrameCount(range.Duration, rate);
    }
}
