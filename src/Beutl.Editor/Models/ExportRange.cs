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

        // The scene's own rate, as the preview's: an export at another rate still begins on the same picture.
        Rational rate = scene.GetFrameRate();
        MediaTime start = scene.Start.Value;
        MediaTime duration = scene.Duration.Value;
        MediaTime first = start.RoundToFrame(rate, MidpointRounding.AwayFromZero);
        MediaTime remaining = start + duration - first;

        // A scene shorter than a frame can have none left after rounding, and then keeps the frame it has.
        return FrameProviderImpl.ToFrameCount(remaining, rate) > 0
            ? new TimeRange(first, remaining)
            : new TimeRange(start, duration);
    }
}
