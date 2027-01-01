using System.Collections.Immutable;

namespace Beutl.Models;

// Names the pictures of the frames of a scene: two pictures of a frame with the same version are the same. An edit gives the
// frames that it changes a version that was never used before, so the earlier ones keep their names and can come back with an
// undo. Immutable.
internal sealed class FrameVersions
{
    // From Start up to the next run. In order, and the first one starts at int.MinValue.
    internal readonly record struct Run(int Start, ulong Version);

    private FrameVersions(ImmutableArray<Run> runs)
    {
        Runs = runs;
    }

    public ImmutableArray<Run> Runs { get; }

    public static FrameVersions Create() => new([new Run(int.MinValue, NewVersion())]);

    // Null when these are no runs of versions.
    public static FrameVersions? FromRuns(ImmutableArray<Run> runs)
    {
        if (runs.IsDefaultOrEmpty || runs[0].Start != int.MinValue) return null;
        for (int i = 1; i < runs.Length; i++)
        {
            if (runs[i].Start <= runs[i - 1].Start) return null;
        }

        return new FrameVersions(runs);
    }

    public ulong this[int frame] => Runs[IndexOf(frame)].Version;

    // The ranges are half-open.
    public FrameVersions Change(IEnumerable<(int Start, int End)> ranges)
    {
        ulong version = NewVersion();
        ImmutableArray<Run> runs = Runs;
        foreach ((int start, int end) in ranges)
        {
            if (start < end) runs = Set(runs, start, end, version);
        }

        return runs == Runs ? this : new FrameVersions(runs);
    }

    // Takes the versions of later for the frames that still have this one.
    public FrameVersions Fill(ulong version, FrameVersions later)
    {
        var builder = ImmutableArray.CreateBuilder<Run>();
        for (int i = 0; i < Runs.Length; i++)
        {
            Run run = Runs[i];
            if (run.Version != version)
            {
                Append(builder, run);
                continue;
            }

            long end = i + 1 < Runs.Length ? Runs[i + 1].Start : long.MaxValue;
            for (int k = later.IndexOf(run.Start); k < later.Runs.Length && later.Runs[k].Start < end; k++)
                Append(builder, later.Runs[k] with { Start = Math.Max(run.Start, later.Runs[k].Start) });
        }

        return new FrameVersions(builder.ToImmutable());
    }

    private int IndexOf(int frame)
    {
        (int low, int high) = (0, Runs.Length - 1);
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (Runs[middle].Start <= frame) low = middle;
            else high = middle - 1;
        }

        return low;
    }

    private static ImmutableArray<Run> Set(ImmutableArray<Run> runs, int start, int end, ulong version)
    {
        var builder = ImmutableArray.CreateBuilder<Run>(runs.Length + 2);
        bool isSet = false;
        for (int i = 0; i < runs.Length; i++)
        {
            Run run = runs[i];
            long runEnd = i + 1 < runs.Length ? runs[i + 1].Start : long.MaxValue;
            if (run.Start < start) Append(builder, run);
            if (!isSet && start < runEnd)
            {
                Append(builder, new Run(start, version));
                isSet = true;
            }

            // What is left of the run behind the range.
            if (runEnd > end && end != int.MaxValue) Append(builder, run with { Start = Math.Max(run.Start, end) });
        }

        return builder.ToImmutable();
    }

    private static void Append(ImmutableArray<Run>.Builder builder, Run run)
    {
        if (builder.Count > 0 && builder[^1].Version == run.Version) return;
        builder.Add(run);
    }

    private static ulong NewVersion() => (ulong)Random.Shared.NextInt64(long.MinValue, long.MaxValue);
}
