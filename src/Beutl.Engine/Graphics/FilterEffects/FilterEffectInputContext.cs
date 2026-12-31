using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;

namespace Beutl.Graphics.Effects;

internal interface IContinuedInput : ISplittable
{
    IProperty<MediaTime> ContinuedDuration { get; }

    // From the start of this piece to the end of the element it was split from. Zero in one never split, and in the
    // last piece, which reaches that end.
    IProperty<MediaTime> UncutDuration { get; }

    void ISplittable.NotifySplitted(bool backward, MediaTime startDelta, MediaTime durationDelta)
    {
        if (backward) MoveCut(startDelta);
    }

    internal void MoveCut(MediaTime delta) => Move(ContinuedDuration, delta);

    // The front piece of a split keeps the end of the uncut element.
    internal void KeepUncutEnd(MediaTime lengthBeforeCut)
    {
        if (UncutDuration.Value < lengthBeforeCut) UncutDuration.Value = lengthBeforeCut;
    }

    // The back piece starts that much later, and stores the end only while it is past its own.
    internal void CarryUncutEnd(MediaTime cut, MediaTime length)
    {
        if (UncutDuration.Value == MediaTime.Zero) return;
        MediaTime rest = UncutDuration.Value - cut;
        UncutDuration.Value = rest > length ? rest : MediaTime.Zero;
    }

    // A roll or slide moves the start while the content, and so the uncut end, stays in place.
    internal void MoveStartKeepingUncutEnd(MediaTime delta)
    {
        if (UncutDuration.Value != MediaTime.Zero) Move(UncutDuration, -delta);
    }

    // Zero is reserved for unsplit inputs. Store a distance of zero or less one flick below it
    // so another edit can recover the origin.
    private static void Move(IProperty<MediaTime> property, MediaTime delta)
    {
        MediaTime stored = property.Value;
        if (delta == MediaTime.Zero) return;
        MediaTime distance = stored < MediaTime.Zero ? new MediaTime(stored.Flicks + 1) : stored;
        distance += delta;
        property.Value = distance > MediaTime.Zero ? distance : new MediaTime(distance.Flicks - 1);
    }
}

/// <summary>The evaluated input immediately before one occurrence of an effect in a drawable's chain.</summary>
/// <remarks>
/// Supplied to <see cref="FilterEffect.Resource.PrepareInput"/> after the complete drawable, including
/// consumed flow, has been evaluated. Sample times use <see cref="EvaluationContext"/>'s clock. Samples
/// include source transforms, opacity and preceding effects in the drawable's parent coordinates.
/// The engine applies the owning drawable's blend mode and the following effects once to RenderInput's
/// output. The engine owns the context and its samples; they stay valid until the drawable is reconciled again
/// or disposed.
/// </remarks>
public sealed class FilterEffectInputContext
{
    private readonly Drawable.Resource _source;
    private readonly FlowNode _flow;
    private readonly FilterEffectInputBoundary _boundary;
    private readonly FilterEffectInputChain _suffix;
    private readonly Dictionary<(MediaTime Time, bool? Continue, bool ContinuedInput, bool? OutsideRange), FilterEffectInputSample> _samples = [];
    // The previous reconciliation's sessions and sources. Reusing them keeps each sample's media readers
    // and caches open across frames instead of reopening them for every sample of every frame.
    private readonly List<FilterEffectInputSlot>? _recycled;
    private bool _disposed;

    internal FilterEffectInputContext(Drawable.Resource source, CompositionContext context,
        IReadOnlyList<FilterEffectInputChain.Entry> chain, int index, List<FilterEffectInputSlot>? recycled = null)
    {
        _source = source;
        _flow = FlowNode.Capture(source)!;
        EvaluationContext = context.WithTime(context.Time);
        Effect = chain[index].Resource;
        _boundary = new(source.RequireOriginal(), chain[index].Location);
        _suffix = new(chain.Skip(index + 1));
        _recycled = recycled;
    }

    /// <summary>A captured clock, output rate, decode policy, domain and cancellation token for this input.</summary>
    public CompositionContext EvaluationContext { get; }

    internal FilterEffect.Resource Effect { get; }

    internal MediaTime InputStart => _flow.Object.Start;

    /// <summary>Evaluates and retains an independent input at <paramref name="time"/>.</summary>
    /// <remarks>
    /// Repeated times reuse the completed sample within this context. The context owns the returned sample, which
    /// must not be used after the owning drawable is reconciled again.
    /// The next reconciliation reevaluates the sample resources at the nearest offset from the clock in place,
    /// so sources keep their media readers. A disabled or out-of-range drawable produces a transparent sample.
    /// An absent boundary in a switched chain means that chain's complete output; an active sampling
    /// boundary always stops recursive sampling.
    /// </remarks>
    public FilterEffectInputSample Evaluate(MediaTime time) => Evaluate(time, continuesBeforeStart: false);

    // A sample of a piece of a split element shows the drawable exactly when the same sample of the uncut element does.
    internal FilterEffectInputSample Evaluate(MediaTime time, MediaTime continuedDuration, MediaTime uncutDuration)
    {
        // At or after the piece's end, the uncut element showed the drawable until its own end. From that end on, and in
        // a piece never split, only a time controller does, whatever an enclosing sample set. The end is a time of the
        // element that holds the effect, so another element's drawable that reaches it by a reference has none.
        if (time >= _flow.Object.TimeRange.Value.End)
        {
            return EvaluateCore(time, null, showsOutsideRange: time < InputStart + uncutDuration
                && ReferenceEquals(FlowNode.GetClipOwner(Effect.RequireOriginal()), FlowNode.GetClipOwner(_flow.Object)));
        }
        if (time >= InputStart) return Evaluate(time);
        // With nothing before the start, an enclosing sample past the end must not show it; one that continues before
        // the start still does.
        if (continuedDuration <= MediaTime.Zero)
            return EvaluateCore(time, null, showsOutsideRange: EvaluationContext.ContinuesBeforeStart ? null : false);
        // Each cut rounds the duration, so after a few cuts it can be a flick or two short of the controller's clock.
        MediaTime first = InputStart - continuedDuration;
        if (EvaluationContext.ContinuesBeforeStart && time == EvaluationContext.Time) first -= new MediaTime(2);
        return EvaluateCore(time, time >= first, continuedInput: true);
    }

    // continuesBeforeStart shows a time before the drawable's start as the clip it was split from showed it.
    internal FilterEffectInputSample Evaluate(MediaTime time, bool continuesBeforeStart)
        => EvaluateCore(time, continuesBeforeStart ? true : null);

    // null inherits the enclosing sample's or controller's answer. An earlier or later sample can need to change it.
    private FilterEffectInputSample EvaluateCore(MediaTime time, bool? continuesBeforeStart, bool continuedInput = false,
        bool? showsOutsideRange = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EvaluationContext.CancellationToken.ThrowIfCancellationRequested();
        var key = (time, continuesBeforeStart, continuedInput, showsOutsideRange);
        if (_samples.TryGetValue(key, out var ready) && !ready.IsDisposed) return ready;

        MediaTime offset = time - EvaluationContext.Time;
        FilterEffectInputSlot slot = ClaimSlot(offset)
            ?? new FilterEffectInputSlot(EvaluationContext.CreateEvaluationSession());
        FilterEffectInputSample? sample = null;
        try
        {
            slot.Offset = offset;
            slot.Session.Update(EvaluationContext, time);
            CompositionContext context = slot.Session.Context;
            context.SampledDrawable = (Drawable)_flow.Object;
            // A sample that continues or inherits a continued trail keeps its mark; an explicit false or a time
            // before the uncut clip's start does not continue it.
            context.IsContinuedInputSample = continuesBeforeStart != false
                && (continuedInput || EvaluationContext.IsContinuedInputSample);
            if (showsOutsideRange is { } shows)
                context.TimeRemappedTarget = shows ? context.SampledDrawable : context.ControllerTarget;
            if (continuesBeforeStart is { } continues)
            {
                context.ContinuesBeforeStart = continues;
                context.TimeRemappedTarget = continues ? context.SampledDrawable : context.ControllerTarget;
            }
            context.InputBoundaries = [.. EvaluationContext.InputBoundaries, _boundary];
            bool visible = _flow.IsVisibleAt(context);
            if (visible)
            {
                bool changed = false;
                slot.Session.Reconcile(_flow, ref slot.Source, ref changed);
            }
            // A hidden sample keeps its slot's source unevaluated for when the drawable is visible again.
            Drawable.Resource? source = visible ? slot.Source : null;
            sample = new FilterEffectInputSample(time, source, slot);
            if (source != null)
            {
                source.SuppressInputBlendMode();
                source.PrepareFilterEffectInput(context, source.EvaluatedInputChain);
            }
            slot.Session.CompleteEvaluation();
            context.CancellationToken.ThrowIfCancellationRequested();
            _samples[key] = sample;
            EvaluationContext.ContainsScene3D |= context.ContainsScene3D;
            return sample;
        }
        catch
        {
            if (sample != null) sample.Dispose();
            else slot.Dispose();
            throw;
        }
    }

    // Samples usually keep their offsets from frame to frame, so the nearest offset continues the same
    // reader position instead of seeking another sample's.
    private FilterEffectInputSlot? ClaimSlot(MediaTime offset)
    {
        if (_recycled is not { Count: > 0 } pool) return null;
        int best = 0;
        for (int i = 1; i < pool.Count; i++)
        {
            if (Distance(pool[i].Offset, offset) < Distance(pool[best].Offset, offset)) best = i;
        }
        FilterEffectInputSlot slot = pool[best];
        pool.RemoveAt(best);
        return slot;

        static MediaTime Distance(MediaTime a, MediaTime b) => a > b ? a - b : b - a;
    }

    /// <summary>Ends this context and its samples, handing what they evaluated to the next reconciliation.</summary>
    internal void Recycle(List<FilterEffectInputSlot> pool)
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var sample in _samples.Values)
        {
            if (!sample.IsDisposed) pool.Add(sample.Detach());
        }
        _samples.Clear();
        _suffix.Dispose();
    }

    internal void Render(GraphicsContext2D context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EvaluationContext.CancellationToken.ThrowIfCancellationRequested();
        using (context.PushNode(_source.ClearsTargetBeforeEffects,
                   static value => new FilterEffectInputCompositeRenderNode(value), static (node, value) => node.Update(value)))
        using (context.PushBlendMode(_source.BlendMode))
        using (context.PushFilterEffect(_suffix.Resource))
        using (ContentIsolationRenderNode.Push(context, contributesToBackdrop: false, preservesTargetClear: true))
        {
            Effect.RenderInput(context, this);
        }
    }

    internal void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        List<Exception>? failures = null;
        foreach (var sample in _samples.Values)
        {
            try { sample.Dispose(); }
            catch (Exception ex) { CleanupFailures.Append(failures ??= [], ex); }
        }
        _samples.Clear();
        _suffix.Dispose();
        CleanupFailures.ThrowIfAny(failures, "Failed to release evaluated effect inputs.");
    }
}

/// <summary>An evaluated source and effect prefix for one time, owned by its input context.</summary>
/// <remarks>
/// At the next reconciliation the engine ends it and reevaluates its resources for the new sample nearest its
/// offset, after which <see cref="IsDisposed"/> is true.
/// </remarks>
public sealed class FilterEffectInputSample
{
    private readonly FilterEffectInputSlot _slot;
    private readonly Drawable.Resource? _source;

    internal FilterEffectInputSample(MediaTime time, Drawable.Resource? source, FilterEffectInputSlot slot)
    {
        Time = time;
        _source = source;
        _slot = slot;
    }

    public MediaTime Time { get; }
    public bool IsDisposed { get; private set; }
    public bool IsVisible => !IsDisposed && _source is { IsEnabled: true };

    /// <summary>The independent evaluated resource. Treat it as read-only; the sample owns it.</summary>
    public Drawable.Resource? Resource
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return _source;
        }
    }

    /// <summary>Records an isolated sample in parent coordinates, including its own transform and opacity.</summary>
    /// <remarks>Isolation follows the sample's actual bounds; it does not expand to or clip at the current frame.</remarks>
    public void Draw(GraphicsContext2D context)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _slot.Session.Context.CancellationToken.ThrowIfCancellationRequested();
        if (_source == null) return;
        using (ContentIsolationRenderNode.Push(context, preservesTargetClear: true))
            context.DrawDrawable(_source);
    }

    /// <summary>Builds a dependency root without starting a renderer or allocating a render target.</summary>
    /// <remarks>The caller owns the returned node and must dispose it before disposing this sample.</remarks>
    public ContainerRenderNode CreateRenderNode(Size availableSize, float outputScale = 1)
    {
        var node = new ContainerRenderNode();
        try
        {
            using var context = new GraphicsContext2D(node, availableSize, outputScale);
            Draw(context);
            return node;
        }
        catch
        {
            node.Dispose();
            throw;
        }
    }

    internal void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        _slot.Dispose();
    }

    // Ends this sample without releasing what it evaluated, so the next reconciliation can reuse it.
    internal FilterEffectInputSlot Detach()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        IsDisposed = true;
        return _slot;
    }
}

// One sample's evaluation session and the source resource evaluated in it. It outlives its sample when the
// next reconciliation reuses it, which keeps the source's media readers and the session's caches open.
internal sealed class FilterEffectInputSlot(CompositionEvaluationSession session) : IDisposable
{
    public CompositionEvaluationSession Session { get; } = session;

    public Drawable.Resource? Source;

    // The sample time relative to the clock of the input that last evaluated this slot.
    public MediaTime Offset;

    public static void DisposeAll(List<FilterEffectInputSlot> slots)
    {
        List<Exception>? failures = null;
        foreach (var slot in slots)
        {
            try { slot.Dispose(); }
            catch (Exception ex) { CleanupFailures.Append(failures ??= [], ex); }
        }
        slots.Clear();
        CleanupFailures.ThrowIfAny(failures, "Failed to release evaluated effect inputs.");
    }

    public void Dispose()
    {
        try { Source?.Dispose(); }
        finally
        {
            Source = null;
            Session.Dispose();
        }
    }
}
