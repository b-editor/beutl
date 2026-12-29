using SkiaSharp;

namespace Beutl.Matting;

// What the tracker saw on one frame, which is used for every subject on it and for the clicks while the pointer moves.
internal interface IEncodedFrame : IDisposable;

// A subject on one frame: the logits of its mask over the whole frame, what stands for it in the memory, and how sure the model is that
// it is there at all.
internal sealed record TrackedMask(float[] Logits, float[] Pointer, float Presence);

// The model's three answers, and how good it takes each one to be.
internal sealed record TrackedCandidates(TrackedMask[] Masks, float[] Scores);

// Says who the subject is on each frame. It is used from one thread at a time.
internal interface ITrackerModel : IDisposable
{
    // The side of the masks, of which there are MaskLength values.
    const int MaskSide = 256;
    const int MaskLength = MaskSide * MaskSide;
    const int PointerLength = 256;

    IEncodedFrame Encode(SKBitmap picture);

    // Prior is the mask that the clicks before the last one made, or null for the first.
    TrackedCandidates Click(IEncodedFrame frame, ReadOnlySpan<SubjectClick> clicks, float[]? prior);

    // What the frame and the mask of the subject on it leave in the memory. A mask that clicks made counts as yes or no.
    float[] Remember(IEncodedFrame frame, float[] logits, bool isClicked);

    // Seven memories and sixteen pointers, the picked frame first and then those followed before this one, in the order they were followed.
    TrackedCandidates Follow(IEncodedFrame frame, IReadOnlyList<float[]> memories, IReadOnlyList<float[]> pointers);
}
