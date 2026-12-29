using System.Collections.Immutable;

namespace Beutl.Matting;

// One subject followed from its anchor in one direction, with what the model keeps of the frames it has been on: the anchor, and the last
// six frames and fifteen pointers before the one that is next.
internal sealed class SubjectTracker
{
    public const int Memories = 7;
    public const int Pointers = 16;
    // The first click takes the largest of the candidates that are nearly as good as the best one, as a click on a shirt is meant for the
    // person more often than for the shirt.
    private const float NearlyBest = 0.6f;

    private readonly ITrackerModel _model;
    private readonly float[] _anchorMemory;
    private readonly float[] _anchorPointer;
    private readonly Queue<float[]> _memories = new(Memories - 1);
    private readonly Queue<float[]> _pointers = new(Pointers - 1);

    private SubjectTracker(ITrackerModel model, float[] anchorMemory, float[] anchorPointer)
    {
        _model = model;
        _anchorMemory = anchorMemory;
        _anchorPointer = anchorPointer;
    }

    // The clicks are applied one after the other, each with the mask of the ones before, so that a later click corrects the mask.
    public static TrackedMask Select(ITrackerModel model, IEncodedFrame frame, ImmutableArray<SubjectClick> clicks)
    {
        ArgumentOutOfRangeException.ThrowIfZero(clicks.Length);
        TrackedMask? chosen = null;
        for (int count = 1; count <= clicks.Length; count++)
            chosen = SelectNext(model, frame, clicks.AsSpan(0, count), chosen?.Logits);
        return chosen!;
    }

    // The mask after the last of the clicks, given the one before it.
    public static TrackedMask SelectNext(ITrackerModel model, IEncodedFrame frame, ReadOnlySpan<SubjectClick> clicks, float[]? prior)
    {
        TrackedCandidates candidates = model.Click(frame, clicks, prior);
        float best = candidates.Scores.Max();
        if (clicks.Length > 1)
            return candidates.Masks[Array.IndexOf(candidates.Scores, best)];

        TrackedMask? largest = null;
        int size = -1;
        for (int i = 0; i < candidates.Masks.Length; i++)
        {
            if (candidates.Scores[i] <= NearlyBest * best)
                continue;

            int count = 0;
            foreach (float logit in candidates.Masks[i].Logits)
                count += logit > 0 ? 1 : 0;
            if (count > size)
                (largest, size) = (candidates.Masks[i], count);
        }

        return largest ?? candidates.Masks[Array.IndexOf(candidates.Scores, best)];
    }

    // Starts at an anchor, whose entry the clicks made.
    public static SubjectTracker Start(ITrackerModel model, IEncodedFrame frame, TrackEntry anchor)
        => new(model, model.Remember(frame, anchor.Logits, isClicked: true), anchor.PointerValues);

    // Follows the subject to the next frame, in the direction of the track.
    public TrackEntry Follow(IEncodedFrame frame)
    {
        var memories = new List<float[]>(Memories);
        var pointers = new List<float[]>(Pointers);
        // The anchor stands first, and also in every place that no frame has filled yet.
        for (int i = _memories.Count; i < Memories; i++)
            memories.Add(_anchorMemory);
        memories.AddRange(_memories);
        for (int i = _pointers.Count; i < Pointers; i++)
            pointers.Add(_anchorPointer);
        pointers.AddRange(_pointers);

        TrackedCandidates candidates = _model.Follow(frame, memories, pointers);
        TrackEntry entry = TrackEntry.Of(candidates.Masks[Array.IndexOf(candidates.Scores, candidates.Scores.Max())]);
        Recall(frame, entry);
        return entry;
    }

    // Takes a frame that was followed before back into the memory, in the order they were followed. Its picture is needed for the last six
    // alone, and is null for the ones before.
    public void Recall(IEncodedFrame? frame, TrackEntry entry)
    {
        if (frame != null)
            Keep(_memories, Memories - 1, _model.Remember(frame, entry.Logits, isClicked: false));
        Keep(_pointers, Pointers - 1, entry.PointerValues);

        static void Keep(Queue<float[]> queue, int count, float[] value)
        {
            while (queue.Count >= count)
                queue.Dequeue();
            queue.Enqueue(value);
        }
    }
}
