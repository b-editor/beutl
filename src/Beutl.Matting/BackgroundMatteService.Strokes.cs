using Beutl.Media.Mattes;
using Microsoft.Extensions.Logging;

namespace Beutl.Matting;

// The strokes of the brush over the mattes. The mattes stay as the models made them: what was painted is laid over them where they are
// drawn, and what is followed to other frames is kept as the tracks of picked subjects are.
public sealed partial class BackgroundMatteService
{
    // The names of the times that following what was painted takes.
    private const string StrokeTime = "strokes";
    private const int MaxTrimmed = 256;
    private const int MaxCorrected = 8;

    // What is left of a track past a frame on which the opposite was painted, which is null where nothing is.
    private readonly Dictionary<(string Path, int Frame, StrokeCorrections Strokes), TrackAnchor?> _trimmed = [];
    // A frame is drawn many times while its element is edited.
    private readonly LinkedList<((BackgroundMatte Matte, StrokeCorrections Strokes, int Frame) Key, BackgroundMatte Corrected)> _corrected = [];
    // What a preview drew without all that was painted for it.
    private readonly HashSet<(string Source, int Frame)> _uncorrected = [];

    // Where a patch stands on a frame: the anchor that it is followed from there, and the frame that this has to be followed to next, which
    // comes before the frame itself where the opposite was painted in between. No anchor where nothing of the patch is left.
    private readonly record struct PatchState(TrackAnchor? Anchor, int Goal, bool IsThere);

    private PatchState FindPatch(string? folder, string source, StrokeCorrections strokes, PaintedPatch patch, int target)
    {
        TrackAnchor anchor = patch.Anchor;
        foreach (int frame in strokes.FindOpposed(patch, target))
        {
            TrackFile file = GetTrackFile(folder, source, anchor);
            (string, int, StrokeCorrections) key = (GetTrackPath(folder, source, anchor), frame, strokes);
            TrackAnchor? next;
            bool isKnown;
            lock (_lock)
                isKnown = _trimmed.TryGetValue(key, out next);
            if (!isKnown)
            {
                if (!file.TryGet(frame, out TrackEntry? entry))
                    return new PatchState(anchor, frame, false);

                next = strokes.Trim(anchor, patch, frame, entry!);
                lock (_lock)
                {
                    if (_trimmed.Count >= MaxTrimmed)
                        _trimmed.Clear();
                    _trimmed[key] = next;
                }
            }

            if (next == null)
                return new PatchState(null, target, true);
            anchor = next;
        }

        return new PatchState(anchor, target, GetTrackFile(folder, source, anchor).Contains(target));
    }

    public BackgroundMatte? FindMatte(BackgroundMatteSubject subject, int frame, bool reducesFlicker)
        => _disposed.IsCancellationRequested ? null : FindForFile(
            new MediaFrame(subject.Path, subject.IsStill ? null : frame, subject.Deinterlace),
            new BackgroundMatteRequest(
                subject.Folder, subject.Accuracy, reducesFlicker, false, CancellationToken.None, subject.Picks, subject.Strokes));

    // Whether all that was painted for a frame has been followed to it. Without the tracker, only what is there already counts.
    private bool IsCorrected(BackgroundMatteSubject subject, string source, int frame)
        => !_models.HasTracker || StrokeCorrections.Of(subject.Strokes, subject.IsStill) is not { } strokes
            || strokes.On(frame).All(patch => FindPatch(subject.Folder, source, strokes, patch, frame).IsThere);

    // The matte with what was painted, as far as it has been followed to the frame.
    private BackgroundMatte Correct(
        BackgroundMatte matte, BackgroundMatteSubject subject, string source, StrokeCorrections strokes, int frame, out bool isComplete)
    {
        isComplete = true;
        lock (_lock)
        {
            foreach (((BackgroundMatte, StrokeCorrections, int) key, BackgroundMatte known) in _corrected)
            {
                if (key == (matte, strokes, frame))
                    return known;
            }
        }

        var followed = new List<(bool Keeps, TrackEntry Entry)>();
        foreach (PaintedPatch patch in strokes.On(frame))
        {
            PatchState state = FindPatch(subject.Folder, source, strokes, patch, frame);
            if (state.Anchor == null)
                continue;
            if (state.IsThere && GetTrackFile(subject.Folder, source, state.Anchor).TryGet(frame, out TrackEntry? entry))
            {
                if (entry!.IsThere)
                    followed.Add((patch.Keeps, entry));
            }
            else
            {
                isComplete = false;
            }
        }

        BackgroundMatte corrected = strokes.Apply(matte, frame, followed, isComplete);
        if (isComplete)
        {
            lock (_lock)
            {
                _corrected.AddFirst(((matte, strokes, frame), corrected));
                if (_corrected.Count > MaxCorrected)
                    _corrected.RemoveLast();
            }
        }

        return corrected;
    }

    // Takes one step of following what was painted towards a frame.
    private TrackStep AdvanceStrokes(TrackPlan plan, int target, ITrackerModel tracker, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BackgroundMatteSubject subject = plan.Subject;
        string source = plan.Sources.Source;
        if (StrokeCorrections.Of(subject.Strokes, subject.IsStill) is not { } strokes)
            return TrackStep.Made;

        // The one that is farthest from its goal goes first, so that those of one frame come to each frame together and share its picture.
        PatchState? behind = null;
        int farthest = -1;
        foreach (PaintedPatch patch in strokes.On(target))
        {
            PatchState state = FindPatch(subject.Folder, source, strokes, patch, target);
            if (state.IsThere)
                continue;

            int distance = Math.Abs(state.Goal - GetReached(plan, state.Anchor!, state.Goal));
            if (distance > farthest)
                (behind, farthest) = (state, distance);
        }

        return behind is { Anchor: { } anchor, Goal: var goal }
            ? Step(plan, anchor, GetTrackFile(plan, anchor), goal, tracker, frame => OnStrokesFollowed(source, frame), cancellationToken)
            : TrackStep.Made;
    }

    // Follows what was painted to the frame of a render that waits.
    private void FollowStrokes(Job job, TrackPlan plan)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(job.CancellationToken, _disposed.Token);
        ITrackerModel tracker = _models.GetTracker(either.Token);
        while (true)
        {
            ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
            // Where it cannot be followed to the frame, the matte is drawn without it.
            if (AdvanceStrokes(plan, (int)job.Key, tracker, job.CancellationToken) != TrackStep.Stepped)
                return;
        }
    }

    // One step of an analysis whose mattes are there, but not all that was painted over them.
    private void StepStrokes(Analysis analysis, MatteSources sources, int frame)
    {
        try
        {
            if (_models.TryGetTracker() is not { } tracker)
                return;

            var plan = new TrackPlan(analysis.Subject, sources);
            switch (AdvanceStrokes(plan, frame, tracker, CancellationToken.None))
            {
                case TrackStep.Made:
                    OnStrokesFollowed(sources.Source, frame);
                    break;
                case TrackStep.PastEnd or TrackStep.Unreachable:
                    s_logger.LogWarning("What was painted could not be followed to a frame that cannot be read");
                    Skip(analysis, sources.Own(frame), frame);
                    break;
            }
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not follow what was painted over a matte");
            FailAnalysis(analysis, sources.Own(frame), frame, ex.Message);
        }
    }

    // A frame to which something painted was followed may have all of it now.
    private void OnStrokesFollowed(string source, int frame)
    {
        List<Analysis> affected = [];
        bool wasDrawn;
        lock (_lock)
        {
            foreach (Analysis analysis in _analyses)
            {
                if (analysis.Sources?.Source != source || !analysis.Uncorrected.Contains(frame)
                    || !IsCorrected(analysis.Subject, source, frame))
                {
                    continue;
                }

                analysis.Uncorrected.Remove(frame);
                analysis.Missing.Remove(frame);
                analysis.MissingSet = null;
                analysis.Made++;
                affected.Add(analysis);
            }

            wasDrawn = _uncorrected.Remove((source, frame));
        }

        foreach (Analysis analysis in affected)
            Conclude(analysis);
        if (affected.Count > 0)
            Changed();
        if (wasDrawn)
            MatteAdded?.Invoke(this, EventArgs.Empty);
    }
}
