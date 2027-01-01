using Beutl.Animation.Easings;

namespace Beutl.Animation;

internal static class KeyFrameInsertion
{
    // Maximum error as a fraction of the original movement for a single spline on each side.
    private const double MostOff = 0.01;

    // Adds a keyframe to animation at keyTime, which is on its clock and has none on that frame. It has the value that the
    // animation makes there. Without an easing, or with the default one, it gets a spline, which has handles to change it by, and
    // the parts on both sides move as the whole did. What holds goes on to hold on both sides.
    public static KeyFrame<T> Insert<T>(KeyFrameAnimation<T> animation, Easing? easing, MediaTime keyTime, Rational? rate = null)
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
                    var before = KeyFrameFit.FitSpline(whole, 0, progress);
                    var after = KeyFrameFit.FitSpline(whole, progress, 1);
                    if (before.Off > MostOff || after.Off > MostOff)
                        return InsertFitted(animation, previous, next, keyTime, rate ?? IFrameRateSource.ReadFromHierarchy(animation));

                    (easing, rest) = (before.Easing, after.Easing);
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

    // At the top of a bounce both ends of the remaining part can have the same value.
    // No easing between them can reproduce the dip. Keep the requested frame and fit
    // the whole movement, sampling the original animation before inserting any keys.
    private static KeyFrame<T> InsertFitted<T>(
        KeyFrameAnimation<T> animation, IKeyFrame previous, IKeyFrame next, MediaTime time, Rational rate)
    {
        MediaTime start = previous.KeyTime.Value, end = next.KeyTime.Value;
        Easing whole = next.Easing.Value;
        // Bound the work even for keys minutes apart. Keep the two endpoints and the playhead exact.
        int left = Steps(time - start), right = Steps(end - time);
        double Offset(double frame) => frame <= left
            ? (time - start).Flicks * (frame / left)
            : (time - start).Flicks + (end - time).Flicks * ((frame - left) / right);

        var samples = new double[2 * (left + right) + 1];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = whole.Ease((float)(Offset(i * 0.5) / (end - start).Flicks));

        List<KeyFrameFit.Key> keys = KeyFrameFit.Fit([new KeyFrameFit.Curve(samples, 0.002)], [left], isLastShown: true);
        var added = new List<KeyFrame<T>>();
        foreach (KeyFrameFit.Key key in keys.Skip(1).SkipLast(1))
        {
            MediaTime at = key.Frame == left ? time
                : (start + new MediaTime((long)Math.Round(Offset(key.Frame)))).RoundToFrame(rate, MidpointRounding.AwayFromZero);
            added.Add(new KeyFrame<T>
            {
                KeyTime = { Value = at },
                Value = { Value = animation.Interpolate(at) },
                Easing = { Value = key.Easing }
            });
        }

        foreach (KeyFrame<T> key in added) animation.KeyFrames.Add(key, out _);
        next.Easing.Value = keys[^1].Easing;
        return added.Single(key => key.KeyTime.Value == time);

        int Steps(MediaTime span) => (int)Math.Clamp(span.ToFrame(rate, MidpointRounding.AwayFromZero), 1, 240);
    }
}
