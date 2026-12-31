namespace Beutl.Animation.Easings;

// Adding a keyframe splits a spline in two, and the control points of each part are shares of what that part rises by. A
// part that hardly rose, as one where the spline passes the value of a keyframe, has huge shares, which would swing the
// value far off once the keyframe that was added takes another value.
internal static class SplitEasingFit
{
    // The easing of a part that rose by oldRise when split was made and rises by newRise now, one for each number of the
    // value. The numbers share the easing, so one factor scales what the control points reach beyond the values of the two
    // keyframes: the one that comes closest to keeping each number's distance, which for one number is the old rise over
    // the new one. It is held within -1 to 1, so a part of one number that rises by less than it did keeps the split's
    // easing, turned over where it goes the other way now. It is held lower where a number would otherwise reach further
    // than the one that rose most did at the split, as a dragged point of a mesh whose other points move would. No control
    // point lies further outside 0 to 1 than the split left it, and a later edit of the keyframe, which fits nothing again,
    // finds no larger shares. split itself is the answer where nothing is left to change.
    public static SplineEasing Fit(SplineEasing split, IReadOnlyList<double> oldRise, IReadOnlyList<double> newRise)
    {
        double along = 0, length = 0, oldLargest = 0, newLargest = 0;
        for (int i = 0; i < newRise.Count; i++)
        {
            along += oldRise[i] * newRise[i];
            length += newRise[i] * newRise[i];
            oldLargest = Math.Max(oldLargest, Math.Abs(oldRise[i]));
            newLargest = Math.Max(newLargest, Math.Abs(newRise[i]));
        }

        // No easing moves a part that does not rise.
        if (length == 0) return split;

        // The largest old rise over the largest new one, multiplied out as the factor is, so that the factor of one number
        // is never touched. Rises too large to multiply leave no number here, and then 1 holds the factor.
        double ratio = oldLargest * newLargest / (newLargest * newLargest);
        double limit = ratio < 1 ? ratio : 1;
        double scale = Math.Clamp(along / length, -limit, limit);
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
