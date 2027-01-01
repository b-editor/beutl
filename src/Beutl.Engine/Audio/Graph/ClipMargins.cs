using Beutl.Media;

namespace Beutl.Audio.Graph;

// How much is heard of a sound before and after its clip. A piece of a split element draws the sound around it as the
// uncut element did.
internal readonly record struct ClipMargins(TimeRange Clip, MediaTime Before, MediaTime After)
{
    // continued is how much lies before the clip, and uncut reaches from the clip's start to the end of the uncut element.
    public static ClipMargins? Create(TimeRange clip, MediaTime continued, MediaTime uncut)
    {
        MediaTime before = continued > MediaTime.Zero ? continued : MediaTime.Zero;
        MediaTime after = uncut > clip.Duration ? uncut - clip.Duration : MediaTime.Zero;
        return before == MediaTime.Zero && after == MediaTime.Zero ? null : new(clip, before, after);
    }
}
