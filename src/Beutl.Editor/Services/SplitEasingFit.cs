using Beutl.Animation.Easings;

namespace Beutl.Editor.Services;

// Adding a keyframe splits a spline in two, and the control points of each part are shares of what that part rises by. A
// part that hardly rose, as one where the spline passes the value of a keyframe, has huge shares, which would swing the
// value far off once the keyframe that was added takes another value.
internal static class SplitEasingFit
{
    // split is what a split left on a part, or what an edit found on one. oldRise is what the part rose by with it, newRise
    // what it rises by now, one for each number of the value. What a control point reaches beyond the values of its two
    // keyframes goes by the old rise over the new one, so it keeps its distance where the part rises by more than it did.
    // That factor is held within -1 to 1: a part that rises by less than it did keeps split, turned over where it goes the
    // other way now. No control point so lies further outside 0 to 1 than in split, and a later edit of the keyframe finds
    // no larger shares. split itself is the answer where nothing is left to change.
    public static SplineEasing Fit(SplineEasing split, IReadOnlyList<double> oldRise, IReadOnlyList<double> newRise)
    {
        double along = 0, length = 0;
        for (int i = 0; i < newRise.Count; i++)
        {
            along += oldRise[i] * newRise[i];
            length += newRise[i] * newRise[i];
        }

        // No easing moves a part that does not rise.
        if (length == 0) return split;

        double scale = Math.Clamp(along / length, -1, 1);
        // At 1 nothing changes. A value that is infinite, as one typed as 1e39 is, leaves no number here.
        if (scale == 1 || double.IsNaN(scale)) return split;

        float y1 = Scale(split.Y1, scale);
        float y2 = Scale(split.Y2, scale);
        if (y1 == split.Y1 && y2 == split.Y2) return split;

        return new SplineEasing(split.X1, y1, split.X2, y2);
    }

    // A share within 0 to 1 holds its control point between the values of the two keyframes, and stays. What lies outside
    // goes by the factor.
    private static float Scale(float share, double scale)
    {
        float inside = Math.Clamp(share, 0, 1);
        return share == inside ? share : (float)(inside + ((share - inside) * scale));
    }
}
