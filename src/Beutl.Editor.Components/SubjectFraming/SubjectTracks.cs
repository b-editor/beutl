using Beutl.Matting;

namespace Beutl.Editor.Components.SubjectFraming;

// A picture of a shot that was looked at, with the time in seconds at which the shot shows it.
internal readonly record struct FramingSample(double Time, PeopleInPicture People);

// The people of one shot, each from picture to picture.
internal sealed class SubjectTracks
{
    // For so long somebody can be out of sight, as behind something, and still be the same.
    private const double GapSeconds = 1.01;
    private const double LeastOverlap = 0.1;
    private const double NearDistance = 0.12;
    // Someone who is no longer recognized is mostly found again right there.
    private const double Reach = 0.03;

    private readonly IReadOnlyList<FramingSample> _samples;
    // By the picture. Whoever takes the most of the pictures comes first.
    private readonly List<SortedList<int, PersonBox>> _tracks;

    private SubjectTracks(IReadOnlyList<FramingSample> samples, List<SortedList<int, PersonBox>> tracks)
    {
        _samples = samples;
        _tracks = tracks;
    }

    public static SubjectTracks Create(IReadOnlyList<FramingSample> samples)
    {
        var tracks = new List<SortedList<int, PersonBox>>();
        for (int i = 0; i < samples.Count; i++)
        {
            IReadOnlyList<PersonBox> boxes = samples[i].People.People;
            var pairs = new List<(double Likeness, int Track, int Box)>();
            for (int track = 0; track < tracks.Count; track++)
            {
                (int before, PersonBox last) = (tracks[track].Keys[^1], tracks[track].Values[^1]);
                if (samples[i].Time - samples[before].Time > GapSeconds) continue;
                for (int box = 0; box < boxes.Count; box++)
                {
                    double overlap = boxes[box].OverlapWith(last);
                    double distance = Math.Abs(boxes[box].CenterX - last.CenterX);
                    double growth = boxes[box].Height / Math.Max(last.Height, 1e-9);
                    if ((overlap > LeastOverlap || distance < NearDistance) && growth is > 0.5 and < 2)
                        pairs.Add((overlap - distance, track, box));
                }
            }

            var taken = new HashSet<int>();
            foreach ((_, int track, int box) in pairs.OrderByDescending(static pair => pair))
            {
                if (tracks[track].Keys[^1] == i || !taken.Add(box)) continue;
                tracks[track].Add(i, boxes[box]);
            }

            for (int box = 0; box < boxes.Count; box++)
            {
                if (!taken.Contains(box)) tracks.Add(new SortedList<int, PersonBox> { [i] = boxes[box] });
            }
        }

        tracks = [.. tracks.OrderByDescending(static track => track.Values.Sum(static box => (double)box.Area))];
        foreach (SortedList<int, PersonBox> track in tracks) BridgeGaps(track, samples);
        return new SubjectTracks(samples, tracks);
    }

    // Whoever is shown the largest over the shot, and while they are away the next one. Null for a picture without anybody.
    public PersonBox?[] FindLargest()
        => [.. Enumerable.Range(0, _samples.Count).Select(i => _tracks.Find(track => track.ContainsKey(i)) is { } track ? track[i] : (PersonBox?)null)];

    // The person at a point of one of the pictures, before and after it. Null where they are not in sight.
    public PersonBox?[] FindPicked(int picked, double x, double y)
    {
        var found = new PersonBox?[_samples.Count];
        SortedList<int, PersonBox>? start = _tracks
            .Where(track => track.TryGetValue(picked, out PersonBox box) && box.Contains((float)x, (float)y))
            .MinBy(track => Math.Abs(track[picked].CenterX - x) + Math.Abs(track[picked].CenterY - y));
        if (start == null) return found;

        Go(1);
        Go(-1);
        return found;

        void Go(int step)
        {
            SortedList<int, PersonBox> current = start;
            double last = start[picked].CenterX;
            for (int i = picked; i >= 0 && i < found.Length; i += step)
            {
                if (!current.ContainsKey(i))
                {
                    SortedList<int, PersonBox>? next = _tracks
                        .Where(track => track.TryGetValue(i, out PersonBox box) && last >= box.X - Reach && last <= box.X + box.Width + Reach)
                        .MinBy(track => Math.Abs(track[i].CenterX - last));
                    if (next == null) continue;
                    current = next;
                }

                found[i] = current[i];
                last = current[i].CenterX;
            }
        }
    }

    private static void BridgeGaps(SortedList<int, PersonBox> track, IReadOnlyList<FramingSample> samples)
    {
        int[] seen = [.. track.Keys];
        for (int at = 0; at + 1 < seen.Length; at++)
        {
            (int from, int to) = (seen[at], seen[at + 1]);
            double length = samples[to].Time - samples[from].Time;
            if (to - from < 2 || length > GapSeconds) continue;
            (PersonBox a, PersonBox b) = (track[from], track[to]);
            for (int i = from + 1; i < to; i++)
            {
                float share = (float)((samples[i].Time - samples[from].Time) / length);
                track.Add(i, new PersonBox(Mix(a.X, b.X), Mix(a.Y, b.Y), Mix(a.Width, b.Width), Mix(a.Height, b.Height), Mix(a.Score, b.Score)));

                float Mix(float one, float other) => one + ((other - one) * share);
            }
        }
    }
}
