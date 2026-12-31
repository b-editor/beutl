using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Media;

namespace Beutl.Graphics.Effects;

// Preview pixels can come from the frame cache. Keep the input coordinates and remapped time of those frames.
internal sealed class EffectEditingFrames
{
    private const int Capacity = 512;
    private readonly Lock _lock = new();
    private readonly Dictionary<MediaTime, (Rect Bounds, MediaTime Time)> _frames = [];
    private readonly Queue<MediaTime> _insertionOrder = [];

    public bool Capture(MediaTime displayedTime, Rect bounds, MediaTime evaluationTime)
    {
        if (!HasArea(bounds)) return false;

        lock (_lock)
        {
            if (!_frames.ContainsKey(displayedTime))
            {
                if (_frames.Count >= Capacity)
                    _frames.Remove(_insertionOrder.Dequeue());
                _insertionOrder.Enqueue(displayedTime);
            }
            _frames[displayedTime] = (bounds, evaluationTime);
        }
        return true;
    }

    // The capture of the frame being evaluated, for when the effect learns its input's bounds only while it runs.
    public Pending Begin(CompositionContext? evaluation)
    {
        MediaTime displayedTime = evaluation?.DisplayedTime ?? MediaTime.Zero;
        return new Pending(this, displayedTime, evaluation?.Time ?? displayedTime);
    }

    // Captures the frame now, or returns the pending capture when the bounds are known only once it renders.
    public Pending? CaptureOrDefer(CompositionContext? evaluation, Rect bounds)
    {
        Pending pending = Begin(evaluation);
        return pending.Capture(bounds) ? null : pending;
    }

    public bool TryGet(MediaTime displayedTime, out (Rect Bounds, MediaTime Time) frame)
    {
        lock (_lock)
            return _frames.TryGetValue(displayedTime, out frame);
    }

    // The captured frame, else the host's bounds. A host passes none where the drawable's own size is in another
    // coordinate space, so the effect waits for a captured frame instead of measuring its parent.
    public (Rect Bounds, MediaTime Time) GetEditingFrame(FilterEffect effect, EditingHandleQuery query)
    {
        MediaTime time = query.Time;
        if (effect.IsEnabled.Value && TryGet(time, out var frame))
            return frame;

        return (HasArea(query.FallbackBounds) ? query.FallbackBounds : Rect.Empty, time);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _frames.Clear();
            _insertionOrder.Clear();
        }
    }

    internal static bool HasArea(Rect bounds) => RenderRectValidation.IsFiniteNonNegative(bounds)
        && bounds.Width > 0 && bounds.Height > 0 && float.IsFinite(bounds.Right) && float.IsFinite(bounds.Bottom);

    internal static void CaptureOnly(Pending capture, CustomFilterEffectContext context)
    {
        if (context is { Intent: RenderIntent.Preview, Purpose: RenderRequestPurpose.Frame })
            capture.Capture(context.Targets.CalculateContentBounds());
    }

    internal static void CaptureRendered(Pending? capture, CustomFilterEffectContext context, Rect bounds)
    {
        if (context is { Intent: RenderIntent.Preview, Purpose: RenderRequestPurpose.Frame } && capture is { } pending)
            pending.Capture(bounds);
    }

    // What a handle drag or a mesh reset writes on an animated property: the key on the frame, or one it adds there, which
    // added then holds. Write after insertion to raise Edited, and fit the parts beside either kind of key.
    internal static void WriteKeyFrame<T>(
        KeyFrameAnimation<T> animation, KeyFrame<T>? key, MediaTime keyTime, T value, AddedKeyFrames added)
    {
        if (key is null) key = added.Add(animation, keyTime);
        else added.Hold(animation, key);
        key.Value.Value = value;
        added.FitEasings();
    }

    internal readonly record struct Pending(EffectEditingFrames Frames, MediaTime DisplayedTime, MediaTime EvaluationTime)
    {
        public bool Capture(Rect bounds) => Frames.Capture(DisplayedTime, bounds, EvaluationTime);
    }
}
