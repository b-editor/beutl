using Beutl.Animation.Easings;

namespace Beutl.Animation;

// Places as few keyframes as a movement needs to look the same: at its peaks and valleys, where it jumps, and where one
// spline cannot follow it from one of these to the next.
internal static class KeyFrameFit
{
    // A keyframe on a frame counted from the start of the movement, with the easing that leads to it.
    internal readonly record struct Key(int Frame, Easing Easing);

    // One number of the value, sampled twice a frame so that what happens between two frames counts too, and how far a
    // keyframed one may lie from it. ToShown leads from the space that keyframes are blended in to the one Tolerance is in.
    internal sealed record Curve(double[] Samples, double Tolerance, Func<double, double>? ToShown = null)
    {
        public double Shown(double value) => ToShown is null ? value : ToShown(value);
    }

    // The control points stay this near to the values of the two keyframes, so that an edit of one does not swing them.
    private const double LowestShare = -1, HighestShare = 2;
    // A peak that stands out by this many tolerances gets a keyframe, which is what one takes hold of to change it.
    private const double PeakTolerances = 1.5;
    private const int FittedSamples = 40;

    // The spline that follows an easing closest from one share of its time to another, and how far it is off at the worst, as a share
    // of the way that the whole easing goes.
    public static (SplineEasing Easing, double Off) FitSpline(Easing easing, double from, double to)
    {
        const int Frames = 60;
        // Close enough to stop looking for a closer one.
        const double Tolerance = 0.001;
        double[] samples = [.. Enumerable.Range(0, (Frames * 2) + 1)
            .Select(i => (double)easing.Ease((float)(from + ((to - from) * i / (Frames * 2)))))];
        (SplineEasing closest, double off) = new Segments([new Curve(samples, Tolerance)], []).FindClosest(0, Frames);
        return (closest, off * Tolerance);
    }

    // The numbers share the keyframes and their easings. keptFrames have a keyframe whether they need one or not, and
    // easings are tried first between two of them, as a loop repeats those of its keyframes. The last frame is not shown unless
    // another movement follows.
    public static List<Key> Fit(
        IReadOnlyList<Curve> curves, IReadOnlyCollection<int>? keptFrames = null, IReadOnlyList<Easing>? easings = null,
        bool isLastShown = false, bool allowHold = true)
    {
        int last = curves[0].Samples.Length / 2;
        var joints = new SortedSet<int>(keptFrames?.Where(frame => frame > 0 && frame < last) ?? []);
        var kept = new SortedSet<int>(joints);
        var frames = new SortedSet<int>();
        foreach (Curve curve in curves)
        {
            foreach (int peak in FindPeaks(curve))
            {
                kept.Add(peak);
                frames.Add(peak);
            }

            for (int frame = 0; frame < last; frame++)
            {
                if (!Jumps(curve, frame)) continue;
                frames.Add(frame);
                frames.Add(frame + 1);
            }
        }

        var segments = new Segments(curves, easings ?? [], allowHold);
        var keys = new List<Key> { new(0, new SplineEasing()) };
        int[] between = [.. frames];
        int next = 0;
        foreach (int joint in joints.Append(last).Where(joint => joint > 0))
        {
            int from = keys[^1].Frame;
            // An easing can have peaks of its own, as one that bounces does.
            if (segments.FindGiven(from, joint) is { } easing)
            {
                keys.Add(new Key(joint, easing));
                continue;
            }

            while (next < between.Length && between[next] <= from) next++;
            for (; next < between.Length && between[next] < joint; next++)
                keys.AddRange(Lead(segments, keys[^1].Frame, between[next]));
            keys.AddRange(Lead(segments, keys[^1].Frame, joint));
        }

        Merge(segments, keys, kept);
        if (joints.Count == 0) ComeToRest(segments, keys, FindRest(curves, last));
        // Nothing is shown after the end of the movement, so a jump there needs no keyframe.
        if (!isLastShown && keys is [_, .., { Easing: HoldEasing } jump] && jump.Frame == last) keys.RemoveAt(keys.Count - 1);
        return keys;
    }

    // The keyframes that lead from one frame to another, the last of them on it.
    private static List<Key> Lead(Segments segments, int from, int to)
    {
        // Halves that each need more than one look better balanced; strides that go as far as they can are fewer at times.
        List<Key> keys = Split(segments, from, to);
        return keys.Count > 2 && Stride(segments, from, to, keys.Count) is { } fewer ? fewer : keys;
    }

    private static List<Key> Split(Segments segments, int from, int to)
    {
        var keys = new List<Key>();
        var rest = new Stack<int>([to]);
        while (rest.TryPeek(out int next))
        {
            if (segments.Find(from, next) is { } easing)
            {
                keys.Add(new Key(next, easing));
                from = rest.Pop();
            }
            else
            {
                rest.Push(segments.FindSplit(from, next));
            }
        }

        return keys;
    }

    // Null unless this takes fewer than limit.
    private static List<Key>? Stride(Segments segments, int from, int to, int limit)
    {
        var keys = new List<Key>();
        while (from < to)
        {
            if (keys.Count + 1 >= limit) return null;

            // One frame always works. How far more does is found as if nothing beyond a frame that does not work could.
            Key reached = new(from + 1, segments.Find(from, from + 1)!);
            int beyond = to + 1;
            for (int stride = 2; reached.Frame + 1 < beyond;)
            {
                int next = beyond > to ? Math.Min(from + stride, to) : (reached.Frame + beyond) / 2;
                if (segments.Find(from, next) is { } easing) reached = new Key(next, easing);
                else beyond = next;
                stride *= 2;
                if (reached.Frame == to) break;
            }

            keys.Add(reached);
            from = reached.Frame;
        }

        return keys;
    }

    // What a split needed on one side can be more than both together do.
    private static void Merge(Segments segments, List<Key> keys, SortedSet<int> kept)
    {
        bool merged;
        do
        {
            merged = false;
            for (int i = keys.Count - 2; i > 0; i--)
            {
                if (kept.Contains(keys[i].Frame) || segments.Find(keys[i - 1].Frame, keys[i + 1].Frame) is not { } easing)
                    continue;

                keys[i + 1] = keys[i + 1] with { Easing = easing };
                keys.RemoveAt(i);
                merged = true;
            }
        }
        while (merged);
    }

    // The value of the last keyframe holds, so a movement that dies away can end where it is as good as still. One that goes on
    // to the end takes no fewer keyframes that way, and keeps its end.
    private static void ComeToRest(Segments segments, List<Key> keys, int rest)
    {
        int before = keys.FindLastIndex(key => key.Frame < rest);
        List<Key> end = before < 0 ? [keys[0]] : Lead(segments, keys[before].Frame, rest);
        if (before + 1 + end.Count >= keys.Count) return;

        keys.RemoveRange(before + 1, keys.Count - before - 1);
        keys.AddRange(end);
    }

    // The first frame whose values are as good as those of all frames after it.
    private static int FindRest(IReadOnlyList<Curve> curves, int last)
    {
        var moves = new bool[last + 1];
        foreach (Curve curve in curves)
        {
            double lowest = double.PositiveInfinity, highest = double.NegativeInfinity;
            for (int sample = last * 2; sample >= 0; sample--)
            {
                double value = curve.Shown(curve.Samples[sample]);
                lowest = Math.Min(lowest, value);
                highest = Math.Max(highest, value);
                if (sample % 2 == 0) moves[sample / 2] |= highest - value > curve.Tolerance || value - lowest > curve.Tolerance;
            }
        }

        return Array.IndexOf(moves, false);
    }

    private static IEnumerable<int> FindPeaks(Curve curve)
    {
        double height = curve.Tolerance * PeakTolerances;
        int last = curve.Samples.Length / 2;
        int lowest = 0, highest = 0, direction = 0;
        double Value(int frame) => curve.Shown(curve.Samples[frame * 2]);
        for (int frame = 1; frame <= last; frame++)
        {
            double value = Value(frame);
            if (value > Value(highest)) highest = frame;
            if (value < Value(lowest)) lowest = frame;
            if (direction >= 0 && Value(highest) - value > height)
            {
                if (highest > 0) yield return highest;
                direction = -1;
                lowest = frame;
            }
            else if (direction <= 0 && value - Value(lowest) > height)
            {
                if (lowest > 0) yield return lowest;
                direction = 1;
                highest = frame;
            }
        }
    }

    // Whether the value goes to that of the next frame at once: in one half of the way, and with little movement beside it.
    private static bool Jumps(Curve curve, int frame)
    {
        double At(int sample) => curve.Shown(curve.Samples[Math.Clamp(sample, 0, curve.Samples.Length - 1)]);
        int sample = frame * 2;
        double way = Math.Abs(At(sample + 2) - At(sample));
        return way > curve.Tolerance * 1.5
            && Math.Min(Math.Abs(At(sample + 1) - At(sample)), Math.Abs(At(sample + 2) - At(sample + 1))) < way * 0.1
            && Math.Max(Math.Abs(At(sample) - At(sample - 1)), Math.Abs(At(sample + 3) - At(sample + 2))) < way * 0.25;
    }

    // The ways from one frame to another. Between two keyframes all numbers go the same share of their way at a time, so
    // one curve, that of the share, stands for them.
    private sealed class Segments(IReadOnlyList<Curve> curves, IReadOnlyList<Easing> easings, bool allowHold = true)
    {
        // An easing that is one of those given matches far closer than one that happens to come near.
        private const double SameEasing = 0.1;
        // A spline whose handles alone are fitted is rarely this far off when moving them in time as well helps.
        private const double WorthRefining = 12;

        private static readonly (double X1, double Y1, double X2, double Y2)[] s_starts =
            [(0.35, 0, 0.65, 1), (0.2, 0.6, 0.6, 1), (0.4, 0, 0.8, 0.4)];

        // The easing that leads from the value of one frame to that of another within the tolerance, or null for none.
        // Between two frames that follow each other there is always one, as no keyframe goes between them.
        public Easing? Find(int from, int to)
        {
            if (FindGiven(from, to) is { } given) return given;

            double[] shares = FindShares(from, to, out bool moves);
            if (!moves)
            {
                var still = new SplineEasing();
                return to - from == 1 || Measure(from, to, still) <= 1 ? still : null;
            }

            if (to - from == 1)
            {
                var straight = new SplineEasing();
                if (!allowHold) return straight;
                var hold = new HoldEasing();
                return MeasureHalves(from, to, hold) < MeasureHalves(from, to, straight) ? hold : straight;
            }

            (double, double, double, double) handles = FitHandles(shares);
            SplineEasing spline = Create(handles);
            double off = Measure(from, to, spline);
            if (off <= 1) return spline;

            if (allowHold)
            {
                var step = new HoldEasing();
                if (Measure(from, to, step) <= 1) return step;
            }

            // Numbers that do not go the same share of their way together are off whatever the easing is.
            if (off > WorthRefining || MeasureApart(from, to, shares) > 1) return null;

            foreach (var start in s_starts.Prepend(handles))
            {
                SplineEasing refined = Create(Refine(shares, start));
                if (Measure(from, to, refined) <= 1) return refined;
            }

            return null;
        }

        // The spline that comes nearest, and how many tolerances it is off at the worst.
        public (SplineEasing Easing, double Off) FindClosest(int from, int to)
        {
            double[] shares = FindShares(from, to, out bool moves);
            (double, double, double, double) handles = moves ? FitHandles(shares) : default;
            SplineEasing closest = moves ? Create(handles) : new SplineEasing();
            double least = Measure(from, to, closest);
            // An easing that gives no number has none to follow.
            if (double.IsPositiveInfinity(least)) return (new SplineEasing(), least);
            if (!moves) return (closest, least);

            foreach (var start in s_starts.Prepend(handles))
            {
                if (least <= 1) break;

                SplineEasing refined = Create(Refine(shares, start));
                double off = Measure(from, to, refined);
                if (off < least) (closest, least) = (refined, off);
            }

            return (closest, least);
        }

        public Easing? FindGiven(int from, int to)
            => easings.FirstOrDefault(easing => Measure(from, to, easing) <= SameEasing)?.Copy();

        // The frame that leaves the least to both sides.
        public int FindSplit(int from, int to)
        {
            const int Tries = 12;
            int best = (from + to) / 2;
            double least = double.PositiveInfinity;
            for (int i = 1; i < Tries; i++)
            {
                int frame = from + (int)Math.Round((to - from) * (i / (double)Tries));
                if (frame <= from || frame >= to) continue;

                double off = Math.Max(MeasureFit(from, frame), MeasureFit(frame, to));
                if (off < least) (best, least) = (frame, off);
            }

            return best;
        }

        private double MeasureFit(int from, int to)
        {
            double[] shares = FindShares(from, to, out bool moves);
            return Measure(from, to, moves ? Create(FitHandles(shares)) : new SplineEasing());
        }

        // How far the keyframed value is off at the worst, where 1 is the tolerance.
        private double Measure(int from, int to, Easing easing)
        {
            if (easing is not HoldEasing) return Measure(from, to, (from * 2) + 1, (to * 2) - 1, easing);

            // The jump itself can come anywhere before the last frame, but there is nothing on the way.
            double worst = Measure(from, to, (from * 2) + 1, (to * 2) - 2, easing);
            foreach (Curve curve in curves)
            {
                double between = curve.Shown(curve.Samples[(to * 2) - 1]);
                worst = Math.Max(worst, Math.Min(
                    Math.Abs(between - curve.Shown(curve.Samples[from * 2])),
                    Math.Abs(between - curve.Shown(curve.Samples[to * 2]))) / curve.Tolerance);
            }

            return worst;
        }

        private double MeasureHalves(int from, int to, Easing easing) => Measure(from, to, (from * 2) + 1, (to * 2) - 1, easing);

        private double Measure(int from, int to, int first, int last, Easing easing)
        {
            double worst = 0;
            for (int sample = first; sample <= last; sample++)
            {
                double share = easing.Ease((float)((sample - (from * 2)) / (double)((to - from) * 2)));
                foreach (Curve curve in curves)
                {
                    double start = curve.Samples[from * 2];
                    double value = start + ((curve.Samples[to * 2] - start) * share);
                    worst = Math.Max(worst, Math.Abs(curve.Shown(value) - curve.Shown(curve.Samples[sample])) / curve.Tolerance);
                }
            }

            return double.IsNaN(worst) ? double.PositiveInfinity : worst;
        }

        // How far the numbers are off with the easing that suits them best at each time.
        private double MeasureApart(int from, int to, double[] shares)
        {
            double worst = 0;
            for (int i = 1; i < shares.Length - 1; i++)
            {
                foreach (Curve curve in curves)
                {
                    double start = curve.Samples[from * 2];
                    double value = start + ((curve.Samples[to * 2] - start) * shares[i]);
                    worst = Math.Max(worst,
                        Math.Abs(curve.Shown(value) - curve.Shown(curve.Samples[(from * 2) + i])) / curve.Tolerance);
                }
            }

            return worst;
        }

        // The share of the way that the numbers have gone at each sample, each of them counting by its tolerance.
        private double[] FindShares(int from, int to, out bool moves)
        {
            int start = from * 2, count = ((to - from) * 2) + 1;
            var shares = new double[count];
            double length = 0;
            foreach (Curve curve in curves)
            {
                double way = (curve.Samples[to * 2] - curve.Samples[start]) / curve.Tolerance;
                length += way * way;
                if (way == 0) continue;

                for (int i = 0; i < count; i++)
                    shares[i] += way * (curve.Samples[start + i] - curve.Samples[start]) / curve.Tolerance;
            }

            // Below this the control points would have to lie far outside of the two values to move anything.
            moves = length > 0.01;
            if (moves)
            {
                for (int i = 0; i < count; i++)
                    shares[i] /= length;
            }

            return shares;
        }

        // The heights of the control points when they lie a third of the time from their keyframes, where the curve is a
        // cubic of the time and the heights follow from two linear equations.
        private static (double, double, double, double) FitHandles(double[] shares)
        {
            double aa = 0, ab = 0, bb = 0, ay = 0, by = 0;
            foreach ((double t, double share) in Pick(shares))
            {
                double s = 1 - t;
                double a = 3 * t * s * s, b = 3 * t * t * s, y = share - (t * t * t);
                aa += a * a;
                ab += a * b;
                bb += b * b;
                ay += a * y;
                by += b * y;
            }

            double determinant = (aa * bb) - (ab * ab);
            if (determinant < 1e-12) return (1 / 3d, 1 / 3d, 2 / 3d, 2 / 3d);
            return (1 / 3d, ((ay * bb) - (by * ab)) / determinant, 2 / 3d, ((by * aa) - (ay * ab)) / determinant);
        }

        // Moves the control points in time too, by Levenberg and Marquardt's steps.
        private static (double, double, double, double) Refine(double[] shares, (double X1, double Y1, double X2, double Y2) start)
        {
            const int Steps = 25;
            (double Time, double Share)[] points = [.. Pick(shares)];
            double[] at = [start.X1, Math.Clamp(start.Y1, LowestShare, HighestShare), start.X2, Math.Clamp(start.Y2, LowestShare, HighestShare)];
            double cost = Cost(points, at, null, null);
            double damping = 1e-3;
            var normal = new double[4, 4];
            var gradient = new double[4];
            for (int step = 0; step < Steps && damping < 1e6; step++)
            {
                Cost(points, at, normal, gradient);
                double[]? change = Solve(normal, gradient, damping);
                double[]? next = change is null ? null :
                [
                    Math.Clamp(at[0] - change[0], 0, 1), Math.Clamp(at[1] - change[1], LowestShare, HighestShare),
                    Math.Clamp(at[2] - change[2], 0, 1), Math.Clamp(at[3] - change[3], LowestShare, HighestShare)
                ];
                double reached = next is null ? double.PositiveInfinity : Cost(points, next, null, null);
                if (reached < cost)
                {
                    bool settled = cost - reached < cost * 1e-4;
                    (at, cost, damping) = (next!, reached, damping / 4);
                    if (settled) break;
                }
                else
                {
                    damping *= 8;
                }
            }

            return (at[0], at[1], at[2], at[3]);
        }

        // The squares of what the curve is off, and their slopes by each of the four numbers.
        private static double Cost((double Time, double Share)[] points, double[] at, double[,]? normal, double[]? gradient)
        {
            if (normal is not null) Array.Clear(normal);
            if (gradient is not null) Array.Clear(gradient);
            double cost = 0;
            Span<double> slope = stackalloc double[4];
            foreach ((double time, double share) in points)
            {
                double u = FindParameter(at[0], at[2], time), s = 1 - u;
                double a = 3 * u * s * s, b = 3 * u * u * s;
                double off = (a * at[1]) + (b * at[3]) + (u * u * u) - share;
                cost += off * off;
                if (normal is null || gradient is null) continue;

                double dx = SlopeOf(at[0], at[2], u), dy = SlopeOf(at[1], at[3], u);
                double steepness = dy / Math.Max(dx, 1e-4);
                slope[0] = -steepness * a;
                slope[1] = a;
                slope[2] = -steepness * b;
                slope[3] = b;
                for (int i = 0; i < 4; i++)
                {
                    gradient[i] += slope[i] * off;
                    for (int j = 0; j < 4; j++)
                        normal[i, j] += slope[i] * slope[j];
                }
            }

            return cost;
        }

        private static double SlopeOf(double first, double second, double u)
        {
            double s = 1 - u;
            return (3 * s * s * first) + (6 * s * u * (second - first)) + (3 * u * u * (1 - second));
        }

        private static double FindParameter(double x1, double x2, double time)
        {
            double low = 0, high = 1, u = time;
            for (int i = 0; i < 30; i++)
            {
                double s = 1 - u;
                double off = (3 * s * s * u * x1) + (3 * s * u * u * x2) + (u * u * u) - time;
                if (Math.Abs(off) < 1e-9) break;
                if (off > 0) high = u;
                else low = u;

                double next = u - (off / SlopeOf(x1, x2, u));
                u = next > low && next < high ? next : (low + high) / 2;
            }

            return u;
        }

        private static double[]? Solve(double[,] normal, double[] gradient, double damping)
        {
            var rows = new double[4, 5];
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 4; j++)
                    rows[i, j] = normal[i, j];
                rows[i, i] += (damping * normal[i, i]) + 1e-12;
                rows[i, 4] = gradient[i];
            }

            for (int column = 0; column < 4; column++)
            {
                int pivot = column;
                for (int row = column + 1; row < 4; row++)
                {
                    if (Math.Abs(rows[row, column]) > Math.Abs(rows[pivot, column])) pivot = row;
                }

                if (Math.Abs(rows[pivot, column]) < 1e-15) return null;
                for (int j = 0; j < 5; j++)
                    (rows[column, j], rows[pivot, j]) = (rows[pivot, j], rows[column, j]);
                for (int row = 0; row < 4; row++)
                {
                    if (row == column) continue;
                    double factor = rows[row, column] / rows[column, column];
                    for (int j = column; j < 5; j++)
                        rows[row, j] -= factor * rows[column, j];
                }
            }

            return [rows[0, 4] / rows[0, 0], rows[1, 4] / rows[1, 1], rows[2, 4] / rows[2, 2], rows[3, 4] / rows[3, 3]];
        }

        // Few enough of the samples to fit to; all of them are measured afterwards.
        private static IEnumerable<(double Time, double Share)> Pick(double[] shares)
        {
            int last = shares.Length - 1;
            int count = Math.Min(last - 1, FittedSamples);
            for (int i = 1; i <= count; i++)
            {
                int sample = (int)Math.Round(i * (last / (double)(count + 1)));
                yield return (sample / (double)last, shares[sample]);
            }
        }

        private static SplineEasing Create((double X1, double Y1, double X2, double Y2) handles)
            => new(
                (float)handles.X1, (float)Math.Clamp(handles.Y1, LowestShare, HighestShare),
                (float)handles.X2, (float)Math.Clamp(handles.Y2, LowestShare, HighestShare));
    }
}
