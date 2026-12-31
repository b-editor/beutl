using Beutl.Animation.Easings;

namespace Beutl.Animation;

internal static class KeyFrameInsertion
{
    // Adds a keyframe to animation at keyTime, which is on its clock and has none on that frame. It has the value that the
    // animation makes there. Without an easing, or with the default one, the parts on both sides move as the whole did: a
    // spline is split in two, and another easing is copied.
    public static KeyFrame<T> Insert<T>(KeyFrameAnimation<T> animation, Easing? easing, MediaTime keyTime)
    {
        bool defaultEasing = easing is null or SplineEasing { X1: 0, Y1: 0, X2: 1, Y2: 1 };
        (IKeyFrame? prevIKeyFrame, IKeyFrame? nextIKeyFrame) = animation.GetPreviousAndNextKeyFrame(keyTime);

        (KeyFrame<T> Next, SplineEasing Right)? split = null;
        if (defaultEasing
            && nextIKeyFrame is KeyFrame<T> nextKeyFrame
            && prevIKeyFrame is KeyFrame<T> prevKeyFrame
            && nextKeyFrame.Easing.Value is SplineEasing existingEasing)
        {
            var duration = nextKeyFrame.KeyTime.Value - prevKeyFrame.KeyTime.Value;
            float t = (float)((double)(keyTime - prevKeyFrame.KeyTime.Value).Flicks / duration.Flicks);
            (easing, SplineEasing right) = SplineEasingHelper.SplitByT(existingEasing, t);
            split = (nextKeyFrame, right);
        }
        else if (defaultEasing && prevIKeyFrame is not null && nextIKeyFrame?.Easing.Value is { } whole and not LinearEasing)
        {
            // Another easing cannot be cut in two, but both parts can move as the whole did. What holds goes on to hold.
            easing = whole.Copy();
        }
        else
        {
            easing ??= new SplineEasing();
        }

        var keyFrame = new KeyFrame<T>
        {
            Value = { Value = animation.Interpolate(keyTime) },
            Easing = { Value = easing },
            KeyTime = { Value = keyTime }
        };

        animation.KeyFrames.Add(keyFrame, out _);
        if (split is { } s)
            s.Next.Easing.Value = s.Right;

        return keyFrame;
    }
}
