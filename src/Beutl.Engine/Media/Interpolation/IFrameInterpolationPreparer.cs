using Beutl.Media.Decoding;
using Beutl.Media.Mattes;

namespace Beutl.Media.Interpolation;

// A video whose frames in between are meant. What is made for them is kept with the project in Folder.
internal readonly record struct InterpolatedVideo(string Path, VideoDeinterlaceOptions Deinterlace, string? Folder);

// Moments has the keys of the moments between two frames that are wanted. See FrameMoment.
internal readonly record struct InterpolatedMoments(InterpolatedVideo Video, MatteFrameSet Moments);

// An IFrameInterpolationProvider that can make what a render that writes its output needs before the render draws, so that neither the
// render thread nor the preview waits for it, and the wait can be shown and canceled.
internal interface IFrameInterpolationPreparer
{
    // Gives what keeps the moments counted as wanted, which the caller disposes when the render is done. Throws
    // FrameInterpolationException where the frames cannot be made.
    Task<IDisposable> PrepareAsync(
        IReadOnlyList<InterpolatedMoments> wanted, IProgress<BackgroundMattePreparationProgress>? progress, CancellationToken cancellationToken);
}
