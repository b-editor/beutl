using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;

namespace Beutl.Engine;

public static class ResourceReconciler
{
    // Evaluates property and reports the clock and substitution of the stand-in that gave its value, if any.
    internal static TValue EvaluateValue<TValue>(
        CompositionContext context, IProperty<TValue> property, out StandInClock? standInClock)
    {
        Dictionary<object, StandInClock>? previous = context.ExchangeStandInClocks(null);
        try
        {
            TValue value = context.Get(property);
            standInClock = context.GetStandInClock(value);
            return value;
        }
        finally
        {
            context.ExchangeStandInClocks(previous);
        }
    }

    // Reconciles an object with the clock and substitution that the stand-in giving it was read with, leaving the
    // rest of the context as it was. The members that hold inner-scene time or targets are cleared while the outer
    // object is reconciled, so they cannot make it act as part of the inner scene.
    internal readonly struct StandInClockScope : IDisposable
    {
        private readonly CompositionContext? _context;
        private readonly MediaTime _time;
        private readonly ObjectSubstitution? _substitution;
        private readonly MediaTime? _standInTimeOffset;
        private readonly bool _keepInputBoundaries;
        private readonly MediaTime? _displayTime;
        private readonly bool _continuesBeforeStart;
        private readonly Drawable? _timeRemappedTarget;
        private readonly Drawable? _controllerTarget;
        private readonly IList<EngineObject.Resource>? _flow;
        private readonly EngineObject? _flowOwner;
        private readonly FlowNode? _replayedFlow;
        private readonly Drawable? _sampledDrawable;
        private readonly IReadOnlyList<FilterEffectInputBoundary> _inputBoundaries;
        private readonly bool _isContinuedInputSample;
        private readonly bool _controllerStartsBeforeTarget;
        private readonly Drawable? _filterEffectHost;
        private readonly (Drawable Owner, MediaTime Time)? _uncutStart;

        private StandInClockScope(CompositionContext context, StandInClock clock, bool keepInputBoundaries)
        {
            _context = context;
            _time = context.Time;
            _substitution = context.Substitution;
            _standInTimeOffset = context.StandInTimeOffset;
            _keepInputBoundaries = keepInputBoundaries;
            _displayTime = context.DisplayTime;
            _continuesBeforeStart = context.ContinuesBeforeStart;
            _timeRemappedTarget = context.TimeRemappedTarget;
            _controllerTarget = context.ControllerTarget;
            _flow = context.Flow;
            _flowOwner = context.FlowOwner;
            _replayedFlow = context.ReplayedFlow;
            _sampledDrawable = context.SampledDrawable;
            _inputBoundaries = context.InputBoundaries;
            _isContinuedInputSample = context.IsContinuedInputSample;
            _controllerStartsBeforeTarget = context.ControllerStartsBeforeTarget;
            _filterEffectHost = context.FilterEffectHost;
            _uncutStart = context.UncutStart;

            context.Time = clock.Time;
            context.Substitution = clock.Substitution;
            context.StandInTimeOffset = (_standInTimeOffset ?? MediaTime.Zero) + (clock.Time - _time);
            context.DisplayTime = null;
            context.ContinuesBeforeStart = false;
            context.TimeRemappedTarget = null;
            context.ControllerTarget = null;
            context.Flow = null;
            context.FlowOwner = null;
            context.ReplayedFlow = null;
            context.SampledDrawable = null;
            if (!keepInputBoundaries)
                context.InputBoundaries = [];
            context.IsContinuedInputSample = false;
            context.ControllerStartsBeforeTarget = false;
            context.FilterEffectHost = null;
            context.UncutStart = null;
        }

        internal static StandInClockScope Enter(CompositionContext context, StandInClock? clock,
            bool keepInputBoundaries = false)
            => clock is { } value ? new StandInClockScope(context, value, keepInputBoundaries) : default;

        public void Dispose()
        {
            if (_context is null) return;
            _context.Time = _time;
            _context.Substitution = _substitution;
            _context.StandInTimeOffset = _standInTimeOffset;
            _context.DisplayTime = _displayTime;
            _context.ContinuesBeforeStart = _continuesBeforeStart;
            _context.TimeRemappedTarget = _timeRemappedTarget;
            _context.ControllerTarget = _controllerTarget;
            _context.Flow = _flow;
            _context.FlowOwner = _flowOwner;
            _context.ReplayedFlow = _replayedFlow;
            _context.SampledDrawable = _sampledDrawable;
            _context.InputBoundaries = _inputBoundaries;
            _context.IsContinuedInputSample = _isContinuedInputSample;
            _context.ControllerStartsBeforeTarget = _controllerStartsBeforeTarget;
            _context.FilterEffectHost = _filterEffectHost;
            _context.UncutStart = _uncutStart;
        }
    }

    /// <summary>
    /// Copies the current value of <paramref name="property"/> into <paramref name="field"/>, stepping
    /// <paramref name="owner"/>'s <see cref="EngineObject.Resource.Version"/> when the value changed.
    /// </summary>
    public static void ReconcileValue<TValue>(
        EngineObject.Resource owner, CompositionContext context, IProperty<TValue> property,
        ref TValue field, ref bool versionBumped)
    {
        TValue newValue = EvaluateValue(context, property, out _);
        TValue oldValue = field;
        field = newValue;
        if (versionBumped)
        {
            return;
        }

        if (!EqualityComparer<TValue>.Default.Equals(newValue, oldValue))
        {
            owner.BumpVersion(ref versionBumped);
        }
    }

    /// <summary>
    /// Makes <paramref name="field"/> the resource of the object <paramref name="property"/> currently holds -
    /// creating, replacing, reconciling or disposing it - and steps <paramref name="owner"/>'s
    /// <see cref="EngineObject.Resource.Version"/> when that changed it.
    /// </summary>
    public static void ReconcileChild<TObject, TResource>(
        EngineObject.Resource owner, CompositionContext context, IProperty<TObject> property,
        ref TResource? field, ref bool versionBumped)
        where TObject : EngineObject? where TResource : EngineObject.Resource
    {
        ReconcileChildCore(owner, context, property, ref field, ref versionBumped, out _);
    }

    internal static void ReconcileChildWithClock<TObject, TResource>(
        EngineObject.Resource owner, CompositionContext context, IProperty<TObject> property,
        ref TResource? field, ref bool versionBumped, out StandInClock? standInClock)
        where TObject : EngineObject? where TResource : EngineObject.Resource
    {
        ReconcileChildCore(owner, context, property, ref field, ref versionBumped, out standInClock);
    }

    private static void ReconcileChildCore<TObject, TResource>(
        EngineObject.Resource owner, CompositionContext context, IProperty<TObject> property,
        ref TResource? field, ref bool versionBumped, out StandInClock? standInClock)
        where TObject : EngineObject? where TResource : EngineObject.Resource
    {
        if (context.SampledDrawable is not null)
        {
            EngineObject.Resource? sampled = field;
            if (owner.TryReconcileSampledChild(property, context, ref sampled))
            {
                field = (TResource?)sampled;
                owner.BumpVersion(ref versionBumped);
                standInClock = null;
                return;
            }
        }
        bool changed = false;
        TObject value = EvaluateValue(context, property, out standInClock);
        using (StandInClockScope.Enter(context, standInClock))
        {
            if (context.Conditions.BypassedFilterEffect is not null && property is IExpressionProperty { IsReference: true })
            {
                ReconcileComparisonReference(context, value, ref field, ref changed);
            }
            else
            {
                ReconcileResource(context, value, ref field, ref changed);
            }
        }
        if (changed)
        {
            owner.BumpVersion(ref versionBumped);
        }
    }

    private static void ReconcileComparisonReference<TObject, TResource>(
        CompositionContext context, TObject value, ref TResource? field, ref bool changed)
        where TObject : EngineObject? where TResource : EngineObject.Resource
    {
        CompositionConditions original = context.Conditions;
        context.Conditions = original with { BypassedFilterEffect = null };
        try
        {
            ReconcileResource(context, value, ref field, ref changed);
        }
        finally
        {
            context.Conditions = original;
        }
    }

    /// <summary>
    /// Makes <paramref name="field"/> hold one resource per item of <paramref name="items"/>, in order -
    /// creating, replacing, reconciling or disposing them - and steps <paramref name="owner"/>'s
    /// <see cref="EngineObject.Resource.Version"/> when that changed any of them.
    /// </summary>
    public static void ReconcileChildren<TItem, TResource>(
        EngineObject.Resource owner, CompositionContext context, IList<TItem> items,
        ref List<TResource> field, ref bool versionBumped)
        where TItem : EngineObject where TResource : EngineObject.Resource
    {
        bool changed = false;
        ReconcileList(context, items, 0, field, ref changed);
        if (changed)
        {
            owner.BumpVersion(ref versionBumped);
        }
    }

    public static void ReconcileListFromFlow<TItem, TResource>(
        CompositionContext context, IListProperty<TItem> property,
        IList<TResource> consumed, List<TResource> field,
        IList<int> versions, ref bool changed)
        where TItem : EngineObject where TResource : EngineObject.Resource
    {
        // consumedを先頭から追加していき、後ろにpropertyの残りを追加する
        if (consumed.Count != versions.Count)
        {
            field.RemoveRange(0, versions.Count);

            versions.Clear();
            for (int i = 0; i < consumed.Count; i++)
            {
                field.Insert(i, consumed[i]);
                versions.Add(consumed[i].Version);
            }

            changed = true;
        }
        else
        {
            // 少なくとも個数は変わっていないので個別に見ていく
            // field[0..consumed.Count]の要素のVersionとversionListを比較
            for (int i = 0; i < consumed.Count; i++)
            {
                var resource = consumed[i];
                if (field[i] != resource)
                {
                    field[i] = resource;
                    changed = true;
                }
                else
                {
                    var oldVersion = versions[i]; // consumed.Count == versionList.Countなのでiは常に有効
                    changed |= oldVersion != resource.Version;
                }

                versions[i] = resource.Version;
            }
        }

        ReconcileListFromProperty(context, property, consumed.Count, field, ref changed);
    }

    public static void ReconcileListFromProperty<TItem, TResource>(
        CompositionContext context, IListProperty<TItem> prop,
        int offsetIndex, IList<TResource> field, ref bool changed)
        where TItem : EngineObject where TResource : EngineObject.Resource
    {
        ReconcileList(context, prop, offsetIndex, field, ref changed);
    }

    private static void ReconcileList<TItem, TResource>(
        CompositionContext context, IList<TItem> items,
        int offsetIndex, IList<TResource> field, ref bool changed)
        where TItem : EngineObject where TResource : EngineObject.Resource
    {
        for (int i = 0; i < items.Count; i++)
        {
            var child = items[i];
            if (i + offsetIndex < field.Count)
            {
                var item = field[i + offsetIndex];
                if (item.GetOriginal() != child)
                {
                    var oldItem = item;
                    item = (TResource)child.ToResource(context);
                    field[i + offsetIndex] = item;
                    changed = true;
                    oldItem.Dispose();
                }
                else if (ReconcileInPlace(item, child, context))
                {
                    changed = true;
                }
            }
            else
            {
                var item = (TResource)child.ToResource(context);
                field.Add(item);
                changed = true;
            }
        }

        // Propertyから削除されたときに対応するため
        if (!changed && field.Count != items.Count + offsetIndex)
        {
            changed = true;
        }

        while (field.Count > items.Count + offsetIndex)
        {
            var oldItem = field[^1];
            field.RemoveAt(field.Count - 1);
            oldItem.Dispose();
        }
    }

    public static void ReconcileResource<TObject, TResource>(
        CompositionContext context, TObject value,
        ref TResource? field, ref bool changed)
        where TObject : EngineObject? where TResource : EngineObject.Resource
    {
        if (value is null)
        {
            if (field is not null)
            {
                field.Dispose();
                field = null;
                changed = true;
            }
        }
        else
        {
            if (field is null)
            {
                field = (TResource)value.ToResource(context);
                changed = true;
            }
            else
            {
                if (field.GetOriginal() != value)
                {
                    var oldField = field;
                    field = (TResource)value.ToResource(context);
                    changed = true;
                    oldField.Dispose();
                }
                else if (ReconcileInPlace(field, value, context))
                {
                    changed = true;
                }
            }
        }
    }

    // Reconciles a resource against the object it was built from and reports whether that moved its Version.
    internal static bool ReconcileInPlace(EngineObject.Resource resource, EngineObject original, CompositionContext context)
    {
        int oldVersion = resource.Version;
        bool versionBumped = false;
        resource.Reconcile(original, context, ref versionBumped);
        return oldVersion != resource.Version;
    }

    internal static bool ReconcileChildrenFromFlow<TItem, TResource>(
        CompositionContext context, IListProperty<TItem> property,
        List<TResource> field, IList<int> versions, EngineObject? owner = null, FlowInputState? inputs = null)
        where TItem : EngineObject where TResource : EngineObject.Resource
    {
        using var consumed = new PooledList<TResource>();
        if (inputs != null && owner != null)
        {
            inputs.Collect(context, owner, consumed);
        }
        else if (context.Flow != null)
        {
            for (int i = context.Flow.Count - 1; i >= 0; i--)
            {
                if (context.Flow[i] is TResource d)
                {
                    consumed.Insert(0, d);
                    context.Flow.RemoveAt(i);
                }
            }
        }

        bool changed = false;
        ReconcileListFromFlow(context, property, consumed, field, versions, ref changed);
        return changed;
    }

    // The leading versions.Count entries came out of the flow and belong to whoever produced them; only
    // the trailing ones, created here from the property, are ours to dispose.
    internal static void ReleaseReconciledChildren<TResource>(List<TResource> field, PooledList<int> versions)
        where TResource : EngineObject.Resource
    {
        for (int i = versions.Count; i < field.Count; i++)
        {
            field[i].Dispose();
        }

        field.Clear();
        versions.Dispose();
    }
}
