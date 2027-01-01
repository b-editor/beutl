using Beutl.Animation.Easings;

namespace Beutl.Animation;

internal static class KeyFrameInsertion
{
    // A spline that is off by more, as a share of the way, is not taken for the rest of an easing. Those of a sine to an
    // exponential one are off by about a hundredth at most, and that of one that bounces by far more.
    private const double MostOff = 0.05;

    // Adds a keyframe to animation at keyTime, which is on its clock and has none on that frame. It has the value that the
    // animation makes there. Without an easing, or with the default one, it gets a spline, which has handles to change it by, and
    // the parts on both sides move as the whole did. The part after it keeps an easing that no spline can follow, such as one
    // that bounces. What holds goes on to hold on both sides.
    public static KeyFrame<T> Insert<T>(KeyFrameAnimation<T> animation, Easing? easing, MediaTime keyTime)
    {
        (IKeyFrame? previous, IKeyFrame? next) = animation.GetPreviousAndNextKeyFrame(keyTime);
        SplineEasing? rest = null;
        if (easing is null or SplineEasing { X1: 0, Y1: 0, X2: 1, Y2: 1 } && previous is not null && next is not null)
        {
            MediaTime duration = next.KeyTime.Value - previous.KeyTime.Value;
            double progress = (double)(keyTime - previous.KeyTime.Value).Flicks / duration.Flicks;
            switch (next.Easing.Value)
            {
                case SplineEasing spline:
                    (easing, rest) = SplineEasingHelper.SplitByT(spline, (float)progress);
                    break;
                // A spline would make the value slide to the new keyframe once that is changed.
                case HoldEasing hold:
                    easing = hold.Copy();
                    break;
                case not LinearEasing and var whole:
                    easing = KeyFrameFit.FitSpline(whole, 0, progress).Easing;
                    (SplineEasing after, double off) = KeyFrameFit.FitSpline(whole, progress, 1);
                    if (off <= MostOff) rest = after;
                    break;
            }
        }

        var keyFrame = new KeyFrame<T>
        {
            Value = { Value = animation.Interpolate(keyTime) },
            Easing = { Value = easing ?? new SplineEasing() },
            KeyTime = { Value = keyTime }
        };

        animation.KeyFrames.Add(keyFrame, out _);
        if (rest is not null)
            next!.Easing.Value = rest;

        return keyFrame;
    }
}
