using Beutl.Animation.Easings;

namespace Beutl.Editor.Services;

// Adding a keyframe splits a spline in two, and the control points of each part are shares of what that part rises by. A
// part that hardly rose, as one where the spline passes the value of a keyframe, has huge shares, which would swing the
// value far off once the keyframe that was added takes another value.
internal static class SplitEasingFit
{
    // The easing of a part that rose by oldRise when split was made and rises by newRise now, one for each number of the
    // value. What a control point reaches beyond the values of its two keyframes keeps its distance, so it does not grow
    // with the rise. split itself is the answer where nothing is left to change.
    public static SplineEasing Fit(SplineEasing split, IReadOnlyList<double> oldRise, IReadOnlyList<double> newRise)
    {
        if (oldRise.SequenceEqual(newRise)) return split;

        double along = 0, length = 0;
        for (int i = 0; i < newRise.Count; i++)
        {
            along += oldRise[i] * newRise[i];
            length += newRise[i] * newRise[i];
        }

        // No easing moves a part that does not rise.
        if (length == 0) return split;

        double scale = along / length;
        float y1 = Scale(split.Y1, scale);
        float y2 = Scale(split.Y2, scale);
        // KeySpline calculates in float, with three times a control point.
        if (!float.IsFinite(3 * y1) || !float.IsFinite(3 * y2) || (y1 == split.Y1 && y2 == split.Y2)) return split;

        return new SplineEasing(split.X1, y1, split.X2, y2);
    }

    // A share within 0 to 1 holds its control point between the values of the two keyframes, and stays. What lies outside
    // goes by the old rise over the new one.
    private static float Scale(float share, double scale)
    {
        float inside = Math.Clamp(share, 0, 1);
        return share == inside ? share : (float)(inside + ((share - inside) * scale));
    }
}
