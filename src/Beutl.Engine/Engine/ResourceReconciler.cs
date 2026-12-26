using Beutl.Collections.Pooled;
using Beutl.Composition;

namespace Beutl.Engine;

public static class ResourceReconciler
{
    /// <summary>
    /// Copies the current value of <paramref name="property"/> into <paramref name="field"/>, stepping
    /// <paramref name="owner"/>'s <see cref="EngineObject.Resource.Version"/> when the value changed.
    /// </summary>
    public static void ReconcileValue<TValue>(
        EngineObject.Resource owner,
        CompositionContext context,
        IProperty<TValue> property,
        ref TValue field,
        ref bool versionBumped
    )
    {
        TValue newValue = context.Get(property);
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
        EngineObject.Resource owner,
        CompositionContext context,
        IProperty<TObject> property,
        ref TResource? field,
        ref bool versionBumped
    )
        where TObject : EngineObject?
        where TResource : EngineObject.Resource
    {
        if (context.SampledDrawable is not null)
        {
            EngineObject.Resource? sampled = field;
            if (owner.TryReconcileSampledChild(property, context, ref sampled))
            {
                field = (TResource?)sampled;
                owner.BumpVersion(ref versionBumped);
                return;
            }
        }
        bool changed = false;
        TObject value = context.Get(property);
        if (
            context.Conditions.BypassedFilterEffect is not null
            && property is IExpressionProperty { IsReference: true }
        )
        {
            ReconcileComparisonReference(context, value, ref field, ref changed);
        }
        else
        {
            ReconcileResource(context, value, ref field, ref changed);
        }
        if (changed)
        {
            owner.BumpVersion(ref versionBumped);
        }
    }

    private static void ReconcileComparisonReference<TObject, TResource>(
        CompositionContext context,
        TObject value,
        ref TResource? field,
        ref bool changed
    )
        where TObject : EngineObject?
        where TResource : EngineObject.Resource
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
        EngineObject.Resource owner,
        CompositionContext context,
        IList<TItem> items,
        ref List<TResource> field,
        ref bool versionBumped
    )
        where TItem : EngineObject
        where TResource : EngineObject.Resource
    {
        bool changed = false;
        ReconcileList(context, items, 0, field, ref changed);
        if (changed)
        {
            owner.BumpVersion(ref versionBumped);
        }
    }

    public static void ReconcileListFromFlow<TItem, TResource>(
        CompositionContext context,
        IListProperty<TItem> property,
        IList<TResource> consumed,
        List<TResource> field,
        IList<int> versions,
        ref bool changed
    )
        where TItem : EngineObject
        where TResource : EngineObject.Resource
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
        CompositionContext context,
        IListProperty<TItem> prop,
        int offsetIndex,
        IList<TResource> field,
        ref bool changed
    )
        where TItem : EngineObject
        where TResource : EngineObject.Resource
    {
        ReconcileList(context, prop, offsetIndex, field, ref changed);
    }

    private static void ReconcileList<TItem, TResource>(
        CompositionContext context,
        IList<TItem> items,
        int offsetIndex,
        IList<TResource> field,
        ref bool changed
    )
        where TItem : EngineObject
        where TResource : EngineObject.Resource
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
        CompositionContext context,
        TObject value,
        ref TResource? field,
        ref bool changed
    )
        where TObject : EngineObject?
        where TResource : EngineObject.Resource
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
    internal static bool ReconcileInPlace(
        EngineObject.Resource resource,
        EngineObject original,
        CompositionContext context
    )
    {
        int oldVersion = resource.Version;
        bool versionBumped = false;
        resource.Reconcile(original, context, ref versionBumped);
        return oldVersion != resource.Version;
    }

    internal static bool ReconcileChildrenFromFlow<TItem, TResource>(
        CompositionContext context,
        IListProperty<TItem> property,
        List<TResource> field,
        IList<int> versions,
        EngineObject? owner = null,
        FlowInputState? inputs = null
    )
        where TItem : EngineObject
        where TResource : EngineObject.Resource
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
