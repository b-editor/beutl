using Beutl.Animation.Easings;
using Beutl.Media;

namespace Beutl.Animation;

internal static class KeyFrameInsertion
{
    // Maximum error as a fraction of the original movement for a single spline on each side.
    private const double MostOff = 0.01;

    // Bounds the memory of the samples kept while fitting a rounded track.
    private const int MostCachedFrames = 1 << 20;

    // Adds a keyframe to animation at keyTime, which is on its clock and has none on that frame. It has the value that the
    // animation makes there. Without an easing, or with the default one, it gets a spline, which has handles to change it by, and
    // the parts on both sides move as the whole did. What holds goes on to hold on both sides.
    public static KeyFrame<T> Insert<T>(KeyFrameAnimation<T> animation, Easing? easing, MediaTime keyTime,
        Rational? rate = null, bool forEdit = false)
    {
        (IKeyFrame? previous, IKeyFrame? next) = animation.GetPreviousAndNextKeyFrame(keyTime);
        SplineEasing? rest = null;
        if (easing is null or SplineEasing { X1: 0, Y1: 0, X2: 1, Y2: 1 } && previous is not null && next is not null)
        {
            MediaTime duration = next.KeyTime.Value - previous.KeyTime.Value;
            double progress = (double)(keyTime - previous.KeyTime.Value).Flicks / duration.Flicks;
            // When typing a new value, keep the two handles of a split spline free
            // to follow the edit. A plain insertion must preserve the displayed frames.
            bool rounded = previous.Value is byte or sbyte or short or ushort or int or uint or long or ulong
                or PixelPoint or PixelSize or PixelRect or FontWeight or bool or Color;
            bool checkFrames = rounded && !(forEdit && next.Easing.Value is SplineEasing or LinearEasing);
            switch (next.Easing.Value)
            {
                case SplineEasing spline:
                    (easing, rest) = SplineEasingHelper.SplitByT(spline, (float)progress);
                    break;
                // A spline would make the value slide to the new keyframe once that is changed.
                case HoldEasing hold:
                    easing = hold.Copy();
                    break;
                case LinearEasing when checkFrames:
                    (easing, rest) = (new SplineEasing(), new SplineEasing());
                    break;
                case not LinearEasing and var whole:
                    var before = KeyFrameFit.FitSpline(whole, 0, progress);
                    var after = KeyFrameFit.FitSpline(whole, progress, 1);
                    if (!rounded && (before.Off > MostOff || after.Off > MostOff))
                        return InsertFitted(animation, previous, next, keyTime, rate ?? IFrameRateSource.ReadFromHierarchy(animation));

                    (easing, rest) = (before.Easing, after.Easing);
                    break;
            }

            if (checkFrames && easing is SplineEasing first && rest is not null)
                return InsertRounded(animation, previous, next, keyTime, rate ?? IFrameRateSource.ReadFromHierarchy(animation), first, rest);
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
        MediaTime origin = previous.KeyTime.Value;
        long duration = (next.KeyTime.Value - origin).Flicks;
        double[]? movement = ComponentAnimations.FindRise(animation, previous.Value!, next.Value!, origin);
        T value = animation.Interpolate(time)!;
        // The original animation stays as it is until every part is fitted, so each frame is sampled once.
        long firstFrame = origin.ToFrame(rate, MidpointRounding.ToNegativeInfinity);
        long frames = next.KeyTime.Value.ToFrame(rate, MidpointRounding.ToPositiveInfinity) - firstFrame + 1;
        (MediaTime At, T Value)[]? samples = frames is > 0 and <= MostCachedFrames ? new (MediaTime, T)[frames] : null;
        bool[]? sampled = samples is null ? null : new bool[frames];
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
            // At fractional rates a boundary frame can round back to the endpoint.
            if (right - left > 1 && MediaTime.FromFrames(left + 1, rate) <= start) left++;
            if (right - left > 1 && MediaTime.FromFrames(right - 1, rate) >= end) right--;
            if (right - left <= 1) return spline;
            if (TryFit(spline) is { } fitted) return fitted;

            MediaTime middle = FindSplit(left, right);
            T sample = animation.Interpolate(middle)!;
            Add(middle, sample, Fit(start, from, middle, sample, Part(start, middle)));
            return Fit(middle, sample, end, to, Part(middle, end));

            SplineEasing? TryFit(SplineEasing candidate)
            {
                double[]? rise = null;
                float step = 0.25f;
                double span = (end - start).Flicks;
                long count = right - left - 1;
                long stride = count >= 256 ? count / 64 : 1;
                for (int pass = 0; pass < 32; pass++)
                {
                    // A few frames in order can already show that no handles fix this part. Only all of them accept it.
                    if (stride > 1 && !Scan(candidate, stride, out _, out _)) return null;
                    if (!Scan(candidate, 1, out int first, out int last)) return null;

                    if (first == 0) return candidate;

                    // With fixed handle times the first height has more influence early
                    // and the second late. Two reversals cannot be fixed by these handles.
                    candidate = new SplineEasing(candidate.X1, Math.Clamp(candidate.Y1 + first * step, -1, 2),
                        candidate.X2, Math.Clamp(candidate.Y2 + last * step, -1, 2));
                    step *= 0.7f;
                }
                return null;

                bool Scan(SplineEasing curve, long every, out int first, out int last)
                {
                    first = last = 0;
                    for (long i = left + 1; i < right; i += every)
                    {
                        (MediaTime at, T expected) = Sample(i);
                        float share = (float)((at - start).Flicks / span);
                        T actual = animation.InterpolateValues(curve.Ease(share), from, to, start, end, at);
                        if (EqualityComparer<T>.Default.Equals(actual, expected)) continue;

                        rise ??= ComponentAnimations.FindRise(from!, to!);
                        if (rise is null || ComponentAnimations.FindRise(actual!, expected!) is not { } error) return false;
                        int correction = 0;
                        for (int channel = 0; channel < rise.Length; channel++)
                        {
                            if (error[channel] == 0) continue;
                            int direction = Math.Sign(error[channel] * rise[channel]);
                            if (direction == 0 || (correction != 0 && correction != direction)) return false;
                            correction = direction;
                        }
                        if (correction == 0 || (last != first && correction == first)) return false;
                        if (first == 0) first = correction;
                        last = correction;
                    }

                    return true;
                }
            }
        }

        (MediaTime At, T Value) Sample(long frame)
        {
            long index = frame - firstFrame;
            if (samples is null || index < 0 || index >= samples.Length)
            {
                MediaTime uncached = MediaTime.FromFrames(frame, rate);
                return (uncached, animation.Interpolate(uncached)!);
            }

            if (!sampled![index])
            {
                MediaTime time = MediaTime.FromFrames(frame, rate);
                samples[index] = (time, animation.Interpolate(time)!);
                sampled[index] = true;
            }

            return samples[index];
        }

        MediaTime FindSplit(long left, long right)
        {
            // Prefer a key close to the unrounded curve. Its rounding error would
            // otherwise affect both parts on either side of it.
            long center = left + (right - left) / 2;
            MediaTime middle = MediaTime.FromFrames(center, rate);
            if (movement is null) return middle;

            double best = double.PositiveInfinity;
            long radius = Math.Min((right - left) / 5, 32);
            for (long i = center - radius; i <= center + radius; i++)
            {
                MediaTime at = MediaTime.FromFrames(i, rate);
                double[] offset = ComponentAnimations.FindRise(animation, previous.Value!, animation.Interpolate(at)!, at)!;
                double progress = next.Easing.Value.Ease((float)Share(at));
                double error = 0;
                for (int channel = 0; channel < movement.Length; channel++)
                    error += Math.Abs(offset[channel] - progress * movement[channel]);
                if (error < best) (middle, best) = (at, error);
            }
            return middle;
        }

        double Share(MediaTime at) => (double)(at - origin).Flicks / duration;

        SplineEasing Part(MediaTime start, MediaTime end)
        {
            if ((end - start).ToFrame(rate, MidpointRounding.ToPositiveInfinity) <= 1) return new SplineEasing();
            return KeyFrameFit.FitSpline(next.Easing.Value, Share(start), Share(end)).Easing;
        }
    }
}
