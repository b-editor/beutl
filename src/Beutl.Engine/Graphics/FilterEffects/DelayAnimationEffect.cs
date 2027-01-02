using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.DelayAnimationEffect), ResourceType = typeof(GraphicsStrings))]
[SuppressResourceClassGeneration]
public partial class DelayAnimationEffect : FilterEffect, IContinuedInput
{
    private DelayAnimationParts? _shownParts;

    public DelayAnimationEffect()
    {
        ScanProperties<DelayAnimationEffect>();
        HideProperty(ContinuedDuration);
        Effect.Value = new FilterEffectGroup();
    }

    // Time already played on the drawable's clock before the start of this piece.
    [Browsable(false)]
    public IProperty<MediaTime> ContinuedDuration { get; } = Property.CreateValue<MediaTime>();

    internal override bool SavesProperty(IProperty property)
        => (!ReferenceEquals(property, ContinuedDuration) || ContinuedDuration.Value != MediaTime.Zero)
            && base.SavesProperty(property);

    [Display(Name = nameof(GraphicsStrings.DelayAnimationEffect_Delay), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Milliseconds)]
    public IExpressionProperty<float> Delay { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.DelayAnimationEffect_DelayMode), Description = nameof(GraphicsStrings.DelayAnimationEffect_DelayMode_Description),
        ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<DelayAnimationMode> DelayMode { get; } = Property.CreateAnimatable(DelayAnimationMode.PerStep);

    [Display(Name = nameof(GraphicsStrings.TextAnimationUnit), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextAnimationUnit> Unit { get; } = Property.CreateAnimatable(TextAnimationUnit.Characters);

    [Display(Name = nameof(GraphicsStrings.DelayAnimationEffect_Order), Description = nameof(GraphicsStrings.DelayAnimationEffect_Order_Description),
        ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<DelayAnimationOrder> Order { get; } = Property.CreateAnimatable(DelayAnimationOrder.Forward);

    [Display(Name = nameof(GraphicsStrings.DelayAnimationEffect_RandomSeed), ResourceType = typeof(GraphicsStrings))]
    [UsedWhen(nameof(Order), DelayAnimationOrder.Random)]
    public IExpressionProperty<int> RandomSeed { get; } = Property.CreateAnimatable(0);

    [Display(Name = nameof(GraphicsStrings.DelayAnimationEffect_Effect), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<FilterEffect?> Effect { get; } = Property.CreateExpression<FilterEffect?>();

    // The parts as a preview drew them last, for the chart of the editor, or null while none has.
    internal DelayAnimationParts? ShownParts => Volatile.Read(ref _shownParts);

    // Raised on the thread that draws.
    internal event EventHandler? ShownPartsChanged;

    // Delay Animation records its effect again for each part when it draws.
    internal override IEnumerable<FilterEffect> GetNestedEffects() => Effect.Value is { } effect ? [effect] : [];

    // Its effect is recorded per part while it draws, after the drawable has evaluated its input.
    internal override bool NestedEffectsCanEvaluateInput => false;

    internal override bool ActsOnParts => true;

    /// <summary>
    /// Applies the child effect to each target at its delayed time, keeping one child resource per target.
    /// </summary>
    private static void ApplyDelayed(
        (DelayAnimationEffect owner, float delay, DelayAnimationMode delayMode, TextAnimationUnit unit, DelayAnimationOrder order, int randomSeed, MediaTime globalTime,
            DelayClock clock, MediaTime standInTimeOffset, FilterEffect childEffect, List<FilterEffect.Resource> cache,
            bool disableResourceShare, CompositionConditions conditions) data,
        CustomFilterEffectContext effectContext)
    {
        int targetCount = effectContext.Targets.Count;
        Span<float> ranks = targetCount <= 128 ? stackalloc float[targetCount] : new float[targetCount];
        float lastRank = DelayAnimationOrdering.ComputeTargetRanks(data.order, data.randomSeed, effectContext.Targets, ranks, data.unit);
        if (data.delayMode == DelayAnimationMode.Total)
            NormalizeTotalRanks(data.order, effectContext.Targets, ranks, lastRank);
        if (effectContext.Intent == RenderIntent.Preview)
        {
            data.owner.ShowParts(data.delayMode, data.unit, data.order, data.randomSeed, effectContext.Targets, ranks);
        }

        for (int i = data.cache.Count; i < targetCount; i++)
        {
            MediaTime delayedTime = GetDelayedTime(data.globalTime, data.delay, ranks[i]);
            data.cache.Add(data.childEffect.ToResource(CreateDelayedContext(
                data.clock,
                delayedTime,
                data.standInTimeOffset,
                data.disableResourceShare,
                data.conditions)));
        }

        while (data.cache.Count > targetCount)
        {
            data.cache[^1].Dispose();
            data.cache.RemoveAt(data.cache.Count - 1);
        }

        // i follows the live list after splits, while j follows the original ranks and resources.
        for (int i = 0, j = 0; j < targetCount; i++, j++)
        {
            EffectTarget target = effectContext.Targets[i];
            if (target.IsEmpty) continue;

            MediaTime delayedTime = GetDelayedTime(data.globalTime, data.delay, ranks[j]);
            var delayedContext = CreateDelayedContext(
                data.clock,
                delayedTime,
                data.standInTimeOffset,
                data.disableResourceShare,
                data.conditions);
            var versionBumped = false;
            data.cache[j].Reconcile(data.childEffect, delayedContext, ref versionBumped);

            if (!data.cache[j].IsEnabled) continue;

            // Forward output scale and working density into the nested re-application.
            using var childFEContext = new FilterEffectContext(
                target.Bounds, effectContext.OutputScale, effectContext.WorkingScale);
            childFEContext.ApplyTransactional(data.cache[j]);

            target.OriginalBounds = target.Bounds.WithX(0).WithY(0);
            using var singleTargets = new EffectTargets();
            singleTargets.Add(target.Clone());
            using var builder = new SKImageFilterBuilder();
            using FilterEffectExecutor executor =
                effectContext.CreateExecutor(singleTargets, builder);
            executor.Apply(childFEContext);
            executor.Flush(false);

            int replacementCount = singleTargets.Count;
            effectContext.Targets.ReplaceAt(i, singleTargets);
            i += replacementCount - 1;
        }
    }

    private void ShowParts(DelayAnimationMode mode, TextAnimationUnit unit, DelayAnimationOrder order, int randomSeed,
        EffectTargets targets, ReadOnlySpan<float> ranks)
    {
        if (ShownParts?.AreFrom(mode, unit, order, randomSeed, targets, ranks) == true) return;

        Volatile.Write(ref _shownParts, DelayAnimationParts.Create(mode, unit, order, randomSeed, targets, ranks));
        ShownPartsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void NormalizeTotalRanks(DelayAnimationOrder order, EffectTargets targets, Span<float> ranks, float last)
    {
        // There may be no part at the visual center. Measure the total from the first occupied rank.
        float first = 0;
        if (order == DelayAnimationOrder.FromCenter)
        {
            first = float.PositiveInfinity;
            for (int i = 0; i < ranks.Length; i++)
            {
                if (ranks[i] >= 0 && !targets[i].IsEmpty)
                    first = Math.Min(first, ranks[i]);
            }
        }

        if (last <= first)
        {
            ranks.Clear();
            return;
        }

        float range = last - first;
        for (int i = 0; i < ranks.Length; i++)
            ranks[i] = Math.Max(ranks[i] - first, 0) / range;
    }

    private static MediaTime GetDelayedTime(MediaTime globalTime, float delay, float rank)
    {
        float milliseconds = delay * Math.Max(rank, 0);
        return float.IsFinite(milliseconds) ? globalTime - MediaTime.FromSeconds(milliseconds / 1000d) : globalTime;
    }

    /// <summary>
    /// Creates the context a delayed copy of the child effect is resolved in, carrying the host's output conditions.
    /// </summary>
    private static CompositionContext CreateDelayedContext(
        in DelayClock clock,
        MediaTime delayedTime,
        MediaTime standInTimeOffset,
        bool disableResourceShare,
        CompositionConditions conditions)
    {
        var context = new CompositionContext(clock.Time)
        {
            StandInTimeOffset = standInTimeOffset,
            DisableResourceShare = disableResourceShare,
            Conditions = conditions,
            FilterEffectHost = clock.Host,
        };
        // A piece of a split element shows a part before its start as the uncut element did, as Echo shows its copies.
        // Without a cut the delayed clock stays as it was, so an element that was never split draws as before.
        if (clock.ContinuedDuration != MediaTime.Zero && clock.Host is { } host)
        {
            // No controller target is copied: the delayed clock of an element never split has none, and with one, the
            // copies that a brush's own Echo or Motion Blur takes past the end would show only in a piece.
            context.ContinuesBeforeStart = clock.ContinuesBeforeStart;
            bool? continues = context.ContinuesInputAt(delayedTime, clock.HostStart, clock.ContinuedDuration);
            context.ContinueInput(host, continues);
            // From the start of the piece on it continues nothing, as in the uncut element. An outer controller that does would
            // go on into a brush that follows another element, whose video would then not wait for its own start.
            context.ContinuesBeforeStart = continues == true;
            if (continues == false)
                context.UncutStart = (host, clock.HostStart - clock.ContinuedDuration);
        }

        context.Time = delayedTime;
        return context;
    }

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    // What the effect reads of its drawable's clock, kept by value while it reconciles: a time controller restores the
    // context once it has reconciled its target, and the delayed resources are made later, while drawing.
    private readonly record struct DelayClock(
        MediaTime Time, MediaTime ContinuedDuration, Drawable? Host, MediaTime HostStart, bool ContinuesBeforeStart);

    public new class Resource : FilterEffect.Resource
    {
        private float _delay;
        private DelayAnimationMode _delayMode;
        private TextAnimationUnit _unit;
        private DelayAnimationOrder _order;
        private int _randomSeed;
        private FilterEffect.Resource? _effect;
        private DelayClock _clock;
        private bool _disableResourceShare;
        private CompositionConditions _conditions = CompositionConditions.Default;
        private MediaTime _childGlobalTime;
        private MediaTime _childStandInTimeOffset;
        private CompositionConditions _childConditions = CompositionConditions.Default;
        private long _fontRevision;
        private readonly List<FilterEffect.Resource> _delayedResources = [];

        public float Delay => _delay;
        public DelayAnimationMode DelayMode => _delayMode;

        public TextAnimationUnit Unit => _unit;

        public DelayAnimationOrder Order => _order;

        public int RandomSeed => _randomSeed;

        public FilterEffect.Resource? Effect => _effect;

        public MediaTime GlobalTime => _clock.Time;

        public bool DisableResourceShare => _disableResourceShare;

        public List<FilterEffect.Resource> DelayedResources => _delayedResources;

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);

            var typed = (DelayAnimationEffect)obj;
            ResourceReconciler.ReconcileValue(this, context, typed.Delay, ref _delay, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, typed.DelayMode, ref _delayMode, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, typed.Unit, ref _unit, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, typed.Order, ref _order, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, typed.RandomSeed, ref _randomSeed, ref versionBumped);
            ResourceReconciler.ReconcileChildWithClock(this, context, typed.Effect, ref _effect, ref versionBumped,
                out StandInClock? effectClock);
            if (_delayedResources.Count > 0 && _delayedResources[0].GetOriginal() != Effect?.GetOriginal())
            {
                foreach (var r in _delayedResources)
                    r.Dispose();
                _delayedResources.Clear();
            }

            DelayClock oldClock = _clock;
            CompositionConditions oldConditions = _conditions;
            MediaTime oldChildTime = _childGlobalTime;
            CompositionConditions oldChildConditions = _childConditions;
            long oldFontRevision = _fontRevision;
            // The copies are on the child's clock. A child from a placement runs on the placement's, which no cut of
            // this drawable's element moved, so nothing of it continues.
            Drawable? host = effectClock is null ? context.FilterEffectHost : null;
            _clock = new DelayClock(
                context.Time,
                context.Get(typed.ContinuedDuration),
                host,
                host?.Start ?? MediaTime.Zero,
                context.ContinuesBeforeStart);
            _disableResourceShare = context.DisableResourceShare;
            CompositionConditions snapshotConditions = context.Conditions.Snapshot();
            _conditions = snapshotConditions;
            _childGlobalTime = effectClock?.Time ?? context.Time;
            // A delayed copy is as far from the enclosing scene's clock as the effect it copies.
            _childStandInTimeOffset = (context.StandInTimeOffset ?? MediaTime.Zero) + (_childGlobalTime - context.Time);
            _childConditions = effectClock is { } clock
                ? snapshotConditions with { Substitution = clock.Substitution }
                : snapshotConditions;
            _fontRevision = context.Fonts?.Revision ?? 0;

            // Catalog and proxy changes must invalidate the cached delayed targets.
            bool selectionChanged = oldConditions.PreferProxy != _conditions.PreferProxy
                || oldConditions.PreferredProxyPreset != _conditions.PreferredProxyPreset
                || !ReferenceEquals(oldConditions.Fonts, _conditions.Fonts)
                || !ReferenceEquals(oldConditions.Decoders, _conditions.Decoders)
                || !ObjectSubstitution.AreEquivalent(oldChildConditions.Substitution, _childConditions.Substitution)
                || !IPropertyValueOverride.AreEquivalent(oldChildConditions.PropertyOverrides, _childConditions.PropertyOverrides)
                || oldFontRevision != _fontRevision;
            if (!versionBumped && (oldClock != _clock || oldChildTime != _childGlobalTime || selectionChanged))
            {
                Version++;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _effect?.Dispose();
                _effect = null;

                foreach (var r in _delayedResources)
                    r.Dispose();
                _delayedResources.Clear();
            }

            base.Dispose(disposing);
        }

        protected override void ApplyTo(FilterEffectContext context)
        {
            // Delaying nothing changes nothing, but running the callback would still move the content's edges.
            if (Effect == null || DoesNothing(Effect)) return;

            FilterEffect childEffect = Effect.RequireOriginal();

            context.CustomEffect(
                (owner: (DelayAnimationEffect)RequireOriginal(), delay: Delay, delayMode: DelayMode, unit: Unit, order: Order, randomSeed: RandomSeed, globalTime: _childGlobalTime,
                 clock: _clock, standInTimeOffset: _childStandInTimeOffset, childEffect, cache: DelayedResources,
                 disableResourceShare: DisableResourceShare,
                 conditions: _childConditions),
                ApplyDelayed,
                CustomFilterEffectOptions.AcceptsMaterializedTargets);
        }

        private static bool DoesNothing(FilterEffect.Resource effect)
            => !effect.IsEnabled
               || (effect is FilterEffectGroup.Resource group && group.Children.All(DoesNothing));
    }
}

internal static class DelayAnimationOrdering
{
    internal static float ComputeTargetRanks(DelayAnimationOrder order, int seed, EffectTargets targets, Span<float> ranks,
        TextAnimationUnit unit)
    {
        if ((!ReadsBounds(order) && targets.ClippedText.Count > 0)
            || targets.Any(static target => target.TextPart.HasValue))
        {
            return TextAnimationOrdering.ComputeUnitRanks(order, seed, unit, targets, ranks);
        }

        Rect?[]? bounds = null;
        if (ranks.Length > 1 && ReadsBounds(order))
        {
            bounds = new Rect?[ranks.Length];
            for (int i = 0; i < ranks.Length; i++)
            {
                EffectTarget target = targets[i];
                if (!target.IsEmpty)
                    bounds[i] = target.Bounds;
            }
        }

        ComputeRanks(order, seed, bounds, ranks);
        return MaximumRank(ranks);
    }

    internal static float MaximumRank(ReadOnlySpan<float> ranks)
    {
        float max = 0;
        foreach (float rank in ranks)
            max = Math.Max(max, rank);
        return max;
    }

    // The orders ComputeRanks places by bounds; every other value, undefined ones included, reads none.
    internal static bool ReadsBounds(DelayAnimationOrder order)
        => order is DelayAnimationOrder.FromCenter
            or DelayAnimationOrder.LeftToRight or DelayAnimationOrder.RightToLeft
            or DelayAnimationOrder.TopToBottom or DelayAnimationOrder.BottomToTop;

    // Positional orders read one bounds entry per rank. Null marks an empty target.
    internal static void ComputeRanks(
        DelayAnimationOrder order, int seed, ReadOnlySpan<Rect?> bounds, Span<float> ranks)
    {
        if (ranks.Length <= 1)
        {
            ranks.Clear();
            return;
        }

        switch (order)
        {
            case DelayAnimationOrder.Reverse:
                for (int i = 0; i < ranks.Length; i++)
                    ranks[i] = ranks.Length - 1 - i;
                break;
            case DelayAnimationOrder.FromCenter:
                ComputeCenterRanks(bounds, ranks);
                break;
            case DelayAnimationOrder.Random:
                ComputeRandomRanks(seed, ranks);
                break;
            case DelayAnimationOrder.LeftToRight:
            case DelayAnimationOrder.RightToLeft:
            case DelayAnimationOrder.TopToBottom:
            case DelayAnimationOrder.BottomToTop:
                ComputePositionRanks(bounds, ranks,
                    horizontal: order is DelayAnimationOrder.LeftToRight or DelayAnimationOrder.RightToLeft,
                    reverse: order is DelayAnimationOrder.RightToLeft or DelayAnimationOrder.BottomToTop);
                break;
            default:
                for (int i = 0; i < ranks.Length; i++)
                    ranks[i] = i;
                break;
        }
    }

    private static void ComputeRandomRanks(int seed, Span<float> ranks)
    {
        Span<(ulong Key, int Index)> keys = ranks.Length <= 128
            ? stackalloc (ulong, int)[ranks.Length]
            : new (ulong, int)[ranks.Length];
        // Part i takes the i-th value of a SplitMix64 stream that starts from the seed's own mixed value. Mixing the
        // seed alone first keeps small seeds, 0 included, from giving the first parts the smallest keys.
        ulong stream = SplitMix64.Mix((uint)seed);
        for (int i = 0; i < keys.Length; i++)
            keys[i] = (SplitMix64.Mix(unchecked(stream + (ulong)i * SplitMix64.Increment)), i);

        keys.Sort();
        for (int rank = 0; rank < keys.Length; rank++)
            ranks[keys[rank].Index] = rank;
    }

    private static void ComputePositionRanks(
        ReadOnlySpan<Rect?> bounds, Span<float> ranks, bool horizontal, bool reverse)
    {
        Span<float> sizes = ranks.Length <= 128 ? stackalloc float[ranks.Length] : new float[ranks.Length];
        int sizeCount = 0;
        float edge = reverse ? float.NegativeInfinity : float.PositiveInfinity;

        for (int i = 0; i < ranks.Length; i++)
        {
            if (bounds[i] is not { } part)
            {
                ranks[i] = float.NaN;
                continue;
            }

            float center = horizontal ? part.Center.X : part.Center.Y;
            ranks[i] = center;
            if (float.IsFinite(center))
                edge = reverse ? Math.Max(edge, center) : Math.Min(edge, center);

            float size = horizontal ? part.Width : part.Height;
            if (size > 0 && float.IsFinite(size))
                sizes[sizeCount++] = size;
        }

        double unit = GetMedianSize(sizes[..sizeCount]);
        for (int i = 0; i < ranks.Length; i++)
        {
            double distance = reverse ? (double)edge - ranks[i] : (double)ranks[i] - edge;
            ranks[i] = DistanceToRank(distance, unit);
        }
    }

    private static void ComputeCenterRanks(ReadOnlySpan<Rect?> bounds, Span<float> ranks)
    {
        Span<float> sizes = ranks.Length <= 128 ? stackalloc float[ranks.Length] : new float[ranks.Length];
        int sizeCount = 0;
        double left = double.PositiveInfinity;
        double top = double.PositiveInfinity;
        double right = double.NegativeInfinity;
        double bottom = double.NegativeInfinity;
        foreach (Rect? entry in bounds)
        {
            if (entry is not { } part || !float.IsFinite(part.X) || !float.IsFinite(part.Y)
                || !float.IsFinite(part.Width) || !float.IsFinite(part.Height))
                continue;

            left = Math.Min(left, part.X);
            top = Math.Min(top, part.Y);
            right = Math.Max(right, (double)part.X + part.Width);
            bottom = Math.Max(bottom, (double)part.Y + part.Height);

            // Use the mean side length so a square has the same unit in every position order.
            float size = (float)(((double)part.Width + part.Height) / 2);
            if (size > 0)
                sizes[sizeCount++] = size;
        }

        double centerX = (left + right) / 2;
        double centerY = (top + bottom) / 2;
        double unit = GetMedianSize(sizes[..sizeCount]);
        for (int i = 0; i < ranks.Length; i++)
        {
            if (bounds[i] is not { } part)
            {
                ranks[i] = 0;
                continue;
            }

            double x = part.X + part.Width / 2d - centerX;
            double y = part.Y + part.Height / 2d - centerY;
            ranks[i] = DistanceToRank(Math.Sqrt(x * x + y * y), unit);
        }
    }

    private static double GetMedianSize(Span<float> sizes)
    {
        sizes.Sort();
        int count = sizes.Length;
        return count == 0 ? 1 : ((double)sizes[(count - 1) / 2] + sizes[count / 2]) / 2;
    }

    private static float DistanceToRank(double distance, double unit)
    {
        float rank = (float)(distance / unit);
        return float.IsFinite(rank) ? rank : 0;
    }
}
