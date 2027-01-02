using Beutl.Media.Mattes;
using Beutl.Media.Source;

namespace Beutl.Media.Interpolation;

// Makes the frames between two frames of a video for FrameInterpolation.OpticalFlow. A host that can do it registers one in the
// DecoderRegistry.
//
// A preview never waits: it shows the nearest frame where nothing is there, and is told by FrameAdded when what it asked for has come. The
// two that find something are called from the render thread, and from others.
internal interface IFrameInterpolationProvider
{
    // Raised on any thread when something that was asked for, and was not there, has come.
    event EventHandler? FrameAdded;

    // The frame at the moment of the request, and any that were made with it, or null while it is not there, which never happens to a
    // request that waits. It is also null where the frames of the pair show no motion that could be followed.
    //
    // Throws FrameInterpolationException where the request waits and the frame cannot be made.
    IReadOnlyList<InterpolatedFrame>? FindFrames(in FrameInterpolationRequest request, VideoFramePair pair);

    // The matte of the frame that FindFrames gives, from those of the two frames, or null where it gives none.
    BackgroundMatte? FindMatte(in FrameInterpolationRequest request, VideoFramePair pair, BackgroundMatte before, BackgroundMatte after);

    // A preview draws a frame of this size again that FindFrames gave before.
    void Reused(PixelSize size)
    {
    }
}

// Frame is the one before the moment, as MediaFrame has it, and Phase and Step are those of the VideoInterpolation. Folder is that of the
// project, which what is made is kept with.
internal readonly record struct FrameInterpolationRequest(
    MediaFrame Frame, int Phase, int Step, string? Folder, bool Waits, CancellationToken CancellationToken)
{
    public FrameMoment Moment => new(Frame.Index ?? 0, Phase);
}

// The caller disposes the picture.
internal readonly record struct InterpolatedFrame(int Phase, Ref<Bitmap> Picture);

// The frames between two frames could not be made, for want of the model or of memory for example.
internal sealed class FrameInterpolationException(string message, Exception? innerException = null) : Exception(message, innerException);
