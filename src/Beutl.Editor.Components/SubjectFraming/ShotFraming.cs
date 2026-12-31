using Beutl.Matting;

namespace Beutl.Editor.Components.SubjectFraming;

// A person that the user clicked on: the time in seconds, and the point as fractions of the picture.
internal readonly record struct SubjectPick(double Time, double X, double Y);

// Where the window goes over the shots of a picture, so that it shows the person.
internal static class ShotFraming
{
    // Somebody who is only found now and then in a shot is more often a mistake than a person.
    private const double LeastShare = 0.1;
    // For less than that, the window waits for somebody who was picked.
    private const double AwaySeconds = 2;
    // What the window shows above the head of somebody who does not fit into it, as a share of its height.
    private const double Headroom = 0.08;

    // samples are in the order of their times. starts has the times at which the shots start, the first of them the start of the picture, and
    // end is when the last one ends. Null where no shot shows anybody.
    public static List<WindowKnot>? Create(
        IReadOnlyList<FramingSample> samples, IReadOnlyList<double> starts, double end, IReadOnlyList<SubjectPick> picks, FramingWay way,
        double window, bool isVertical)
    {
        var path = new List<WindowKnot>();
        bool isAnyoneThere = false;
        for (int shot = 0; shot < starts.Count; shot++)
        {
            double start = starts[shot];
            double stop = shot + 1 < starts.Count ? starts[shot + 1] : end;
            FramingSample[] own = [.. samples.Where(sample => IsWithin(sample.Time))];
            SubjectPick? pick = picks.Where(pick => IsWithin(pick.Time)).Select(static pick => (SubjectPick?)pick).LastOrDefault();
            List<WindowKnot>? knots = own.Length == 0 ? null : CreateShot(own, pick, stop);
            isAnyoneThere |= knots != null;
            // One place for all of the shot counts from its start. Without anybody the middle of the picture is as good as any other.
            if (knots is null or [_]) knots = [new(start, knots?[0].Center ?? 0.5)];
            if (path.Count == 0)
            {
                path.AddRange(knots);
                continue;
            }

            if (knots[0].Center != path[^1].Center) path.Add(new(start, knots[0].Center, IsJump: true));
            // Where the shot starts with a rest, the path says so already.
            path.AddRange(knots.Where(knot => knot.Time > path[^1].Time));

            bool IsWithin(double time) => time >= start && (time < stop || shot == starts.Count - 1);
        }

        return isAnyoneThere ? path : null;

        List<WindowKnot>? CreateShot(FramingSample[] own, SubjectPick? pick, double stop)
        {
            double[] times = [.. own.Select(static sample => sample.Time)];
            PersonBox?[] boxes = FindBoxes(own, pick);
            double?[] places = [.. boxes.Select((box, i) => box is { } found ? FindPlace(found, own[i].People.Faces, window, isVertical) : (double?)null)];
            int there = places.Count(static place => place != null);
            return there == 0 || (pick == null && there < LeastShare * places.Length)
                ? null
                : WindowPath.Create(way, times, Fill(times, places), window, stop);
        }
    }

    // The person that the window follows, picture by picture.
    public static PersonBox?[] FindBoxes(IReadOnlyList<FramingSample> shot, SubjectPick? pick)
    {
        SubjectTracks tracks = SubjectTracks.Create(shot);
        if (pick is not { } picked) return tracks.FindLargest();

        int nearest = Enumerable.Range(0, shot.Count).MinBy(i => Math.Abs(shot[i].Time - picked.Time));
        PersonBox?[] boxes = tracks.FindPicked(nearest, picked.X, picked.Y);
        // While they are not there for a while, as before they come, the others are more than an empty place.
        PersonBox?[] largest = tracks.FindLargest();
        for (int from = 0; from < boxes.Length; from++)
        {
            if (boxes[from] != null) continue;

            int to = from;
            while (to + 1 < boxes.Length && boxes[to + 1] == null) to++;
            double start = shot[Math.Max(0, from - 1)].Time;
            double end = shot[Math.Min(boxes.Length - 1, to + 1)].Time;
            if (end - start > AwaySeconds) Array.Copy(largest, from, boxes, from, to - from + 1);
            from = to;
        }

        return boxes;
    }

    // The middle of the person, moved only as far as it takes to keep the face in the window.
    public static double FindPlace(PersonBox box, IReadOnlyList<PersonBox> faces, double window, bool isVertical)
    {
        double place = isVertical ? Math.Min(box.CenterY, box.Y + ((0.5 - Headroom) * window)) : box.CenterX;
        PersonBox[] own =
        [
            .. faces.Where(face => face.CenterX >= box.X && face.CenterX <= box.X + box.Width
                && face.CenterY >= box.Y - 0.05 && face.CenterY <= box.Y + (0.6 * box.Height)),
        ];
        if (own.Length == 0) return place;

        PersonBox face = own.MaxBy(static face => face.Area);
        (double start, double length) = isVertical ? (face.Y, face.Height) : (face.X, face.Width);
        double low = start + (1.25 * length) - (window / 2);
        double high = start - (0.25 * length) + (window / 2);
        return low <= high ? Math.Clamp(place, low, high) : start + (length / 2);
    }

    // In between straight on, and at the ends where they were seen last.
    private static double[] Fill(double[] times, double?[] places)
    {
        var filled = new double[places.Length];
        int before = -1;
        for (int i = 0; i < places.Length; i++)
        {
            if (places[i] is not { } place) continue;
            for (int gap = before + 1; gap < i; gap++)
            {
                filled[gap] = before < 0
                    ? place
                    : filled[before] + ((place - filled[before]) * (times[gap] - times[before]) / (times[i] - times[before]));
            }

            filled[i] = place;
            before = i;
        }

        if (before >= 0) Array.Fill(filled, filled[before], before, filled.Length - before);
        return filled;
    }
}
