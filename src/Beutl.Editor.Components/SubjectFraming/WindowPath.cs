namespace Beutl.Editor.Components.SubjectFraming;

// How the part of a picture that the frame shows goes along with a person.
internal enum FramingWay
{
    WhenNeeded,
    Always,
    Fixed,
}

// Where the middle of that part, the window, is at a time in seconds: a fraction of the width of the picture, or of its height. Between two
// of them it moves with SineEaseInOut. A jump is a cut, up to which the one before holds.
internal readonly record struct WindowKnot(double Time, double Center, bool IsJump = false);

// The path of the window over one shot, from the places that the person was found at. The numbers are those that did best on 29 clips of
// DAVIS 2017 with one person: less than 80% of the person was in the window on 8% of the frames, as often as with a window that always
// follows, with a sixth of its keyframes.
internal static class WindowPath
{
    // Of the length of the window: as far as the person can go from its middle before it moves.
    private const double DeadZone = 0.15;
    // And as far as that can be exceeded where steps in one direction become one movement.
    private const double Slack = 0.05;
    private const double PanSeconds = 0.5;
    // Where it stands for less, it is on its way.
    private const double LeastHoldSeconds = 1;
    private const double SmoothedInterval = 0.3;
    private const double Same = 1e-9;
    private const double Instant = 1e-3;

    // times and places have the same length, which is not zero, and window is the length of the window. The shot goes on until end.
    public static List<WindowKnot> Create(FramingWay way, double[] times, double[] places, double window, double end)
    {
        if (way == FramingWay.Fixed) return [new(times[0], Clamp(Median(places), window))];

        double[] smooth = Smooth(times, places, window);
        return way == FramingWay.Always
            ? [.. times.Zip(smooth, static (time, place) => new WindowKnot(time, place))]
            : MoveWhenNeeded(times, smooth, window, end);
    }

    // As far as the window can go without leaving the picture.
    public static double Clamp(double center, double window) => window >= 1 ? 0.5 : Math.Clamp(center, window / 2, 1 - (window / 2));

    public static double Evaluate(IReadOnlyList<WindowKnot> knots, double time)
    {
        if (time <= knots[0].Time) return knots[0].Center;

        for (int i = 1; i < knots.Count; i++)
        {
            if (time >= knots[i].Time) continue;
            (WindowKnot from, WindowKnot to) = (knots[i - 1], knots[i]);
            if (to.IsJump) return from.Center;
            double progress = (time - from.Time) / Math.Max(to.Time - from.Time, 1e-6);
            return from.Center + ((to.Center - from.Center) * (0.5 - (0.5 * Math.Cos(Math.PI * progress))));
        }

        return knots[^1].Center;
    }

    private static List<WindowKnot> MoveWhenNeeded(double[] times, double[] places, double window, double end)
    {
        double reach = DeadZone * window;
        List<(int First, int Last, double Center)> holds = FindHolds(places, 2 * reach);
        var knots = new List<WindowKnot>();
        for (int i = 0; i < holds.Count; i++)
        {
            double center = holds[i].Center;
            // The movement is centered on the moment when the person leaves, as what comes is known.
            double start = i == 0 ? times[0] : Leaves(i - 1) + (PanSeconds / 2);
            double stop = i == holds.Count - 1 ? end : Leaves(i) - (PanSeconds / 2);
            start = Math.Min(start, end);
            stop = Math.Max(stop, times[0]);
            if (stop - start > Instant)
            {
                knots.Add(new(start, center));
                knots.Add(new(stop, center));
                continue;
            }

            double middle = Math.Min(Math.Max((start + stop) / 2, times[0]), end);
            if (knots.Count > 0 && middle <= knots[^1].Time + Instant) middle = Math.Min(knots[^1].Time + Instant, end);
            knots.Add(new(middle, center));
        }

        Simplify(knots, times, places, reach + (Slack * window));
        return Trim(knots);

        double Leaves(int hold) => (times[holds[hold].Last] + times[holds[hold + 1].First]) / 2;
    }

    // Stretches in which the person stays within a band, with the middle of what they use of it.
    private static List<(int First, int Last, double Center)> FindHolds(double[] places, double band)
    {
        var holds = new List<(int, int, double)>();
        for (int i = 0; i < places.Length;)
        {
            double low = places[i];
            double high = places[i];
            int next = i + 1;
            while (next < places.Length && Math.Max(high, places[next]) - Math.Min(low, places[next]) <= band)
            {
                low = Math.Min(low, places[next]);
                high = Math.Max(high, places[next]);
                next++;
            }

            holds.Add((i, next - 1, (low + high) / 2));
            i = next;
        }

        return holds;
    }

    // Takes knots out of one movement in one direction: first short holds, which are two knots, then single ones.
    private static void Simplify(List<WindowKnot> knots, double[] times, double[] places, double limit)
    {
        bool isChanged = true;
        while (isChanged)
        {
            isChanged = false;
            for (int count = 2; count >= 1; count--)
            {
                for (int at = 1; at + count < knots.Count;)
                {
                    if (CanLeaveOut(at, count))
                    {
                        List<WindowKnot> shorter = [.. knots[..at], .. knots[(at + count)..]];
                        if (Fits(shorter, knots[at - 1].Time, knots[at + count].Time))
                        {
                            knots.RemoveRange(at, count);
                            isChanged = true;
                            continue;
                        }
                    }

                    at++;
                }
            }
        }

        bool CanLeaveOut(int at, int count)
        {
            if (!IsOneWay(at - 1, at + count)) return false;

            return count == 2
                ? Math.Abs(knots[at].Center - knots[at + 1].Center) < Same && knots[at + 1].Time - knots[at].Time < LeastHoldSeconds
                : !EndsHold(at, at - 1) && !EndsHold(at, at + 1);
        }

        bool IsOneWay(int from, int to)
        {
            bool goesUp = true;
            bool goesDown = true;
            for (int i = from; i < to; i++)
            {
                double step = knots[i + 1].Center - knots[i].Center;
                goesUp &= step >= -Same;
                goesDown &= step <= Same;
            }

            return goesUp || goesDown;
        }

        bool EndsHold(int at, int other)
            => other >= 0 && other < knots.Count
                && Math.Abs(knots[other].Center - knots[at].Center) < Same && Math.Abs(knots[other].Time - knots[at].Time) >= LeastHoldSeconds;

        // Whether the person stays as near to the middle as allowed, or as near as before.
        bool Fits(List<WindowKnot> shorter, double from, double to)
        {
            double now = 0;
            double before = 0;
            for (int i = 0; i < times.Length; i++)
            {
                if (times[i] < from || times[i] > to) continue;
                now = Math.Max(now, Math.Abs(Evaluate(shorter, times[i]) - places[i]));
                before = Math.Max(before, Math.Abs(Evaluate(knots, times[i]) - places[i]));
            }

            return now <= Math.Max(limit, before + Same);
        }
    }

    // Without the knots that change nothing: the middle one of three that are equal, and equal ones at both ends.
    private static List<WindowKnot> Trim(List<WindowKnot> knots)
    {
        var kept = new List<WindowKnot>();
        foreach (WindowKnot knot in knots)
        {
            if (kept.Count >= 2 && Math.Abs(kept[^1].Center - knot.Center) < Same && Math.Abs(kept[^2].Center - knot.Center) < Same)
                kept.RemoveAt(kept.Count - 1);
            kept.Add(knot);
        }

        if (kept.Count >= 2 && Math.Abs(kept[0].Center - kept[1].Center) < Same) kept.RemoveAt(0);
        if (kept.Count >= 2 && Math.Abs(kept[^1].Center - kept[^2].Center) < Same) kept.RemoveAt(kept.Count - 1);
        return kept;
    }

    // One that was found somewhere else for a moment is no movement.
    private static double[] Smooth(double[] times, double[] places, double window)
    {
        var smooth = new double[places.Length];
        bool isDense = places.Length >= 3 && times[1] - times[0] < SmoothedInterval;
        for (int i = 0; i < smooth.Length; i++)
        {
            double place = isDense && i > 0 && i < smooth.Length - 1 ? Median(places[(i - 1)..(i + 2)]) : places[i];
            smooth[i] = Clamp(place, window);
        }

        return smooth;
    }

    private static double Median(double[] values)
    {
        double[] sorted = [.. values.Order()];
        int middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
