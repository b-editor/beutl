namespace Beutl.Speech.Editing;

// Words and silences of a text that are to be cut, brought back or corrected. The shown items are those that one can see between them.
// A silence that is cut keeps breath seconds on each side.
internal sealed class TranscriptSelection(
    SpeechTimeline timeline, IEnumerable<TranscriptItem> shown, IReadOnlySet<TranscriptItem> selected, double breath = SpeechTimeline.DefaultBreath)
{
    // Those that follow each other, in one element and all of them there or all of them cut.
    public IReadOnlyList<TranscriptItem[]> Runs { get; } = FindRuns(shown, selected);

    public bool CanCut => selected.Any(static item => !item.IsCut) && !selected.Any(static item => item.Clip.IsLocked);

    public bool CanRestore => selected.Count > 0 && selected.All(static item => item is { IsCut: true, Clip.IsLocked: false });

    public bool CanCorrect => selected.Count > 0 && selected.All(static item => item is { IsCut: false, IsSilence: false }) && Runs.Count == 1;

    // Of the scene.
    public double Seconds => Runs.Sum(run => GetRange(run) is var range ? Math.Max(0, range.End - range.Start) / run[0].Clip.Speed : 0);

    // Up to the next word where that follows at once. A silence at an end of it keeps a breath.
    public SpeechRange GetRange(TranscriptItem[] run)
    {
        (TranscriptItem first, TranscriptItem last) = (run[0], run[^1]);
        (double least, double most) = first.Cut is { } cut ? (cut.Start, cut.End) : (first.Clip.MediaStart, first.Clip.MediaEnd);
        // As long in the scene at every speed.
        double kept = breath * first.Clip.Speed;
        double start = first.MediaStart + Keep(first);
        double end = last.MediaEnd - Keep(last);
        // Nor does a moment stay in front of the first word.
        if (!first.IsSilence && start - least < 0.25 && !timeline.IsPreceded(first))
            start = least;
        if (!last.IsSilence)
        {
            double next = timeline.FindNext(last) is { } following ? Math.Min(following.MediaStart, most) : most;
            if (next - end < 0.25)
                end = Math.Max(end, next);
        }

        return new SpeechRange(start, end);

        // No more than all of it, as the word beside it is to be cut.
        double Keep(TranscriptItem item) => item is { IsSilence: true, IsCut: false } ? Math.Min(kept, item.MediaEnd - item.MediaStart) : 0;
    }

    private static List<TranscriptItem[]> FindRuns(IEnumerable<TranscriptItem> shown, IReadOnlySet<TranscriptItem> selected)
    {
        var runs = new List<TranscriptItem[]>();
        var current = new List<TranscriptItem>();
        foreach (TranscriptItem item in shown)
        {
            if (current.Count > 0
                && (!selected.Contains(item) || current[^1].Clip != item.Clip || current[^1].Cut != item.Cut))
            {
                runs.Add([.. current]);
                current.Clear();
            }

            if (selected.Contains(item))
                current.Add(item);
        }

        if (current.Count > 0)
            runs.Add([.. current]);
        return runs;
    }
}
