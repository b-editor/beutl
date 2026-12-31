using Beutl.Media;
using Beutl.Media.Interpolation;

namespace Beutl.Matting.Interpolation;

// Finds how two frames of a video move towards a moment between them. It is used by one thread at a time.
internal interface IFrameMotionModel : IDisposable
{
    // The two of pair show something that moves.
    FrameMotion Find(VideoFramePair pair, float time);
}

// The model that this computer can run.
internal interface IFrameMotionModelSource : IDisposable
{
    // What is made is kept by it. Null where there is no model for this computer.
    string? Name { get; }

    // Raised on any thread when a download starts, goes on, ends or fails.
    event Action? StatusChanged;

    ModelStatus GetStatus();

    // Has the model downloaded because something needs it, but not once the user has stopped that.
    void Start();

    // Has it downloaded for the user. Returns whether it is there.
    Task<bool> InstallAsync(CancellationToken cancellationToken);

    // Stops the download for the user.
    void Cancel();

    // Gives the model, which has been downloaded.
    IFrameMotionModel Open();
}

// Makes frames of one size while they are drawn. It is used by one thread at a time.
internal interface ILiveInterpolator : IDisposable
{
    // The frames at times, each between 0 and 1 and later than the one before. The two of pair show something that moves.
    Bitmap[] Make(Bitmap before, Bitmap after, ReadOnlySpan<float> times);
}
