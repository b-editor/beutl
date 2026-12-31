namespace Beutl.Media.Interpolation;

// How a video that has something to interpolate is drawn at a time: at Moment, Step 64ths of a frame before the next picture that is
// drawn of it, or 0 where that is not known. Folder is that of the project.
internal readonly record struct VideoInterpolation(FrameInterpolation Kind, FrameMoment Moment, int Step, string? Folder)
{
    // A video of 29.97 frames a second in a scene of 30 is not a slow one.
    private const double SlowerThan = 0.99;

    // How many frames of the video pass from one frame of the scene to the next.
    public static double GetStep(Rational videoRate, Rational sceneRate, float speed)
        => videoRate.Numerator > 0 && videoRate.Denominator > 0 && sceneRate.Numerator > 0 && sceneRate.Denominator > 0
            ? videoRate.ToDouble() / sceneRate.ToDouble() * speed / 100
            : 0;

    // Whether there is anything to interpolate. Where the frames of the video are as close as those of the scene, or closer, each frame
    // of the scene shows one of them. A video that stands still shows one as well, but one that slows down until it does goes on being
    // interpolated, or it would jump to a frame at the end.
    public static bool HasEffect(double step, bool isSpeedAnimated) => step < SlowerThan && (step > 0 || isSpeedAnimated);
}
