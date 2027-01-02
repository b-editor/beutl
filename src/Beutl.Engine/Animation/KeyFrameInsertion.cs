using Beutl.Animation.Easings;
using Beutl.Media;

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
                    if (previous.Value is byte or sbyte or short or ushort or int or uint or long or ulong
                        or PixelPoint or PixelSize or PixelRect or FontWeight or bool or Color)
                    {
                        return InsertRounded(animation, previous, next, keyTime, rate ?? IFrameRateSource.ReadFromHierarchy(animation),
                            before.Easing, after.Easing);
                    }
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

        var curve = new KeyFrameFit.Curve(samples, 0.002);
        List<KeyFrameFit.Key> keys = KeyFrameFit.Fit([curve], [left], isLastShown: true, allowHold: false);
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

    // Rounding a key, clipping a color or switching a boolean changes what the next segment
    // can represent. Test the actual animator on the scene's grid before changing any keys.
    private static KeyFrame<T> InsertRounded<T>(KeyFrameAnimation<T> animation, IKeyFrame previous, IKeyFrame next,
        MediaTime time, Rational rate, SplineEasing before, SplineEasing after)
    {
        var added = new List<KeyFrame<T>>();
        T value = animation.Interpolate(time)!;
        SplineEasing first = Fit(previous.KeyTime.Value, (T)previous.Value!, time, value, before);
        var requested = Add(time, value, first);
        SplineEasing last = Fit(time, value, next.KeyTime.Value, (T)next.Value!, after);
        foreach (KeyFrame<T> key in added) animation.KeyFrames.Add(key, out _);
        next.Easing.Value = last;
        return requested;

        KeyFrame<T> Add(MediaTime at, T sample, SplineEasing spline)
        {
            var key = new KeyFrame<T> { KeyTime = { Value = at }, Value = { Value = sample }, Easing = { Value = spline } };
            added.Add(key);
            return key;
        }

        SplineEasing Fit(MediaTime start, T from, MediaTime end, T to, SplineEasing spline)
        {
            long left = start.ToFrame(rate, MidpointRounding.ToNegativeInfinity);
            long right = end.ToFrame(rate, MidpointRounding.ToPositiveInfinity);
            for (long i = left + 1; i < right; i++)
            {
                MediaTime at = MediaTime.FromFrames(i, rate);
                if (at <= start || at >= end) continue;
                float share = (float)((double)(at - start).Flicks / (end - start).Flicks);
                T actual = animation.InterpolateValues(spline.Ease(share), from, to, start, end, at);
                if (EqualityComparer<T>.Default.Equals(actual, animation.Interpolate(at))) continue;

                // Halve only a segment that failed. Straight splines suffice between adjacent frames.
                MediaTime middle = MediaTime.FromFrames(left + (right - left) / 2, rate);
                if (middle <= start || middle >= end) middle = at;
                T sample = animation.Interpolate(middle)!;
                Add(middle, sample, Fit(start, from, middle, sample, new SplineEasing()));
                return Fit(middle, sample, end, to, new SplineEasing());
            }

            return spline;
        }
    }
}
