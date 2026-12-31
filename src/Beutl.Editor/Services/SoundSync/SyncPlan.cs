using Beutl.ProjectSystem;

namespace Beutl.Editor.Services.SoundSync;

// Where a block goes: Own is what it has the same sound with as Anchor, which has its place already. Move is by how many seconds.
internal sealed record SyncPlacement(SyncBlock Block, SyncSource Anchor, SyncSource Own, SoundMatch Match, double Move)
{
    // What is shorter does not count.
    private const double LeastDrift = 0.015;

    // How long the two are together, and how far apart they are at the end of it once they fit in the middle: a recorder that runs a little
    // faster than another one.
    public (double Seconds, double Drift) Drift
    {
        get
        {
            (double from, double to) = FindCommonTime(Anchor, Own, Match);
            if (Match.Drift is not { } drift || to <= from) return (0, 0);

            double seconds = (to - from) / Anchor.Speed;
            return (seconds, seconds * Math.Abs((Own.Speed / (Anchor.Speed * (1 - drift))) - 1));
        }
    }

    public bool IsDrifting => Drift.Drift >= LeastDrift;

    // The time of the file of the anchor that lies in the middle of what the two show together.
    public static double FindMiddle(SyncSource anchor, SyncSource own, SoundMatch match)
        => FindCommonTime(anchor, own, match) is var (from, to) && to > from ? (from + to) / 2 : match.At;

    // From and to are the wrong way round for two that are never seen together.
    public static (double From, double To) FindCommonTime(SyncSource anchor, SyncSource own, SoundMatch match)
        => (Math.Max(anchor.Offset, own.Offset + match.Shift),
            Math.Min(anchor.Offset + (anchor.Length * anchor.Speed), own.Offset + (own.Length * own.Speed) + match.Shift));
}

// Blocks that belong to one event. The first one stays where it is, and so do the other pictures of its file, which someone has cut.
internal sealed class SyncGroup(SyncBlock first)
{
    public List<SyncBlock> Blocks { get; } = [first];

    public List<SyncPlacement> Placements { get; } = [];
}

// Tells which blocks have the same sound, and where they go. A block that has nothing in common with the first one can still have it with one
// that was placed already, such as two takes of a camera along one long recording.
internal static class SyncPlan
{
    // match gives where the second file has the sound of the first one.
    public static List<SyncGroup> Create(IEnumerable<SyncBlock> blocks, Func<string, string, SoundMatch?> match)
    {
        // The picture stays, as titles and music are placed by it. What is locked cannot move at all.
        List<SyncBlock> left =
        [
            .. blocks.OrderByDescending(static block => block.IsLocked)
                .ThenByDescending(static block => block.Picture is not null)
                .ThenBy(static block => block.Picture?.Element.ZIndex.Value ?? 0)
                .ThenBy(static block => block.Lead.Start.Value)
                .ThenBy(static block => block.Lead.ZIndex.Value),
        ];
        var groups = new List<SyncGroup>();
        while (left.Count > 0)
        {
            SyncBlock first = left[0];
            left.RemoveAt(0);
            var group = new SyncGroup(first);
            groups.Add(group);
            if (first.Picture is { } picture)
                Take(block => block.Picture?.Path == picture.Path);

            var starts = new Dictionary<SyncBlock, double>();
            while (left.Where(static block => !block.IsLocked).Select(block => Place(block, group.Blocks, starts, match)).FirstOrDefault(static placement => placement is not null) is { } placed)
            {
                left.Remove(placed.Block);
                group.Blocks.Add(placed.Block);
                group.Placements.Add(placed);
                starts[placed.Block] = placed.Move;
            }

            void Take(Predicate<SyncBlock> takes)
            {
                group.Blocks.AddRange(left.FindAll(takes));
                left.RemoveAll(takes);
            }
        }

        return groups;
    }

    private static SyncPlacement? Place(
        SyncBlock block, List<SyncBlock> placed, Dictionary<SyncBlock, double> moves, Func<string, string, SoundMatch?> match)
    {
        string[] there = [.. placed.SelectMany(static other => other.Sources).Select(static source => source.Path).Distinct()];
        string[] own = [.. block.Sources.Select(static source => source.Path).Distinct()];
        // One file has its sound at the same time everywhere.
        foreach (string path in own)
        {
            if (there.Contains(path)) return PlaceBy(path, path, SoundMatch.SameFile);
        }

        foreach (string other in there)
        {
            foreach (string path in own)
            {
                if (match(other, path) is { } found) return PlaceBy(other, path, found);
            }
        }

        return null;

        // Several elements can show parts of one file, and need not lie as they were recorded. The two that show most of the same count.
        SyncPlacement PlaceBy(string other, string path, SoundMatch found)
        {
            (SyncBlock Block, SyncSource Anchor, SyncSource Own) best = (
                from one in placed
                from anchor in one.Sources
                where anchor.Path == other
                from source in block.Sources
                where source.Path == path
                select (one, anchor, source)).MaxBy(pair => SyncPlacement.FindCommonTime(pair.anchor, pair.source, found) is var (from, to) ? to - from : 0);
            double time = SyncPlacement.FindMiddle(best.Anchor, best.Own, found);
            double at = best.Anchor.Start + moves.GetValueOrDefault(best.Block) + ((time - best.Anchor.Offset) / best.Anchor.Speed);
            double start = at - ((time - found.ShiftAt(time) - best.Own.Offset) / best.Own.Speed);
            return new SyncPlacement(block, best.Anchor, best.Own, found, start - best.Own.Start);
        }
    }
}
