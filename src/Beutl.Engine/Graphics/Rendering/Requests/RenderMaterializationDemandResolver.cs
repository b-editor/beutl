using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shaders;

namespace Beutl.Graphics.Rendering.Requests;

internal static class RenderMaterializationDemandResolver
{
    private static readonly IReadOnlySet<RenderFragmentReference> s_emptySet =
        new HashSet<RenderFragmentReference>(ReferenceEqualityComparer.Instance);

    private const byte FlagHasResult = 1;
    private const byte FlagHasReplayDemand = 2;
    private const byte FlagHasMaterializedDemand = 4;
    private const byte FlagMaterializedUse = 8;
    private const byte FlagEffectClassUse = 16;
    private const byte FlagOtherUse = 32;

    private enum DemandUse : byte
    {
        ReplayTarget,
        MaterializeValue,
    }

    private readonly record struct PendingDemand(
        RenderFragmentReference Fragment,
        float Demand,
        DemandUse Use,
        bool UseSupplyFallback,
        bool? IsEffectClassConsumer);

    public static RenderMaterializationDemandResolution Resolve(
        IReadOnlyList<RenderFragmentReference> roots,
        float outputScale,
        float maxWorkingScale,
        IReadOnlySet<RenderFragmentReference> cacheBoundaries,
        RecordedRenderGraph graph)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(graph);
        if (!float.IsFinite(outputScale) || outputScale <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(outputScale),
                outputScale,
                "The output density must be finite and positive.");
        }

        int n = graph.Fragments.Length;
        if (n == 0 || roots.Count == 0)
        {
            return new RenderMaterializationDemandResolution(
                DenseFragmentReferenceScaleMap.Empty,
                s_emptySet);
        }

        float sanitizedMaxWorkingScale = RenderScaleUtilities.SanitizeMaxWorkingScale(maxWorkingScale);
        float rootDemand = MathF.Min(outputScale, sanitizedMaxWorkingScale);
        bool hasCacheBoundaries = cacheBoundaries.Count > 0;

        var resultValues = new EffectiveScale[n];
        var replayDemands = new float[n];
        var materializedDemands = new float[n];
        var flags = new byte[n];
        int resultCount = 0;
        bool anyEffectClassUse = false;

        var pending = new Stack<PendingDemand>(Math.Max(roots.Count, 16));
        for (int index = roots.Count - 1; index >= 0; index--)
        {
            pending.Push(new PendingDemand(
                roots[index],
                rootDemand,
                DemandUse.ReplayTarget,
                UseSupplyFallback: false,
                IsEffectClassConsumer: null));
        }

        while (pending.TryPop(out var item))
        {
            RenderFragmentReference fragment = item.Fragment;
            if (hasCacheBoundaries
                && item.Use == DemandUse.ReplayTarget
                && cacheBoundaries.Contains(fragment))
            {
                pending.Push(new PendingDemand(
                    fragment,
                    item.Demand,
                    DemandUse.MaterializeValue,
                    item.UseSupplyFallback,
                    IsEffectClassConsumer: false));
                continue;
            }

            int idx = checked((int)fragment.Id!.Value.Value - 1);
            float demand = ResolveDemand(
                fragment,
                item.Demand,
                item.UseSupplyFallback,
                sanitizedMaxWorkingScale);

            byte f = flags[idx];
            bool outputDemandChanged;
            if ((f & FlagHasResult) == 0)
            {
                f |= FlagHasResult;
                resultValues[idx] = EffectiveScale.At(demand);
                resultCount++;
                outputDemandChanged = true;
            }
            else if (resultValues[idx].Value < demand)
            {
                resultValues[idx] = EffectiveScale.At(demand);
                outputDemandChanged = true;
            }
            else
            {
                outputDemandChanged = false;
            }

            if (outputDemandChanged && (f & FlagMaterializedUse) != 0)
            {
                pending.Push(new PendingDemand(
                    fragment,
                    demand,
                    DemandUse.MaterializeValue,
                    UseSupplyFallback: false,
                    IsEffectClassConsumer: null));
            }

            if (item.Use == DemandUse.MaterializeValue)
            {
                f |= FlagMaterializedUse;
                if (item.IsEffectClassConsumer is true)
                {
                    f |= FlagEffectClassUse;
                    anyEffectClassUse = true;
                }
                else if (item.IsEffectClassConsumer is false)
                {
                    f |= FlagOtherUse;
                }

                float selectedDemand = resultValues[idx].Value;
                if ((f & FlagHasMaterializedDemand) != 0 && materializedDemands[idx] >= selectedDemand)
                {
                    flags[idx] = f;
                    continue;
                }

                f |= FlagHasMaterializedDemand;
                flags[idx] = f;
                materializedDemands[idx] = selectedDemand;

                EnqueueMaterializedInputs(
                    fragment,
                    selectedDemand,
                    sanitizedMaxWorkingScale,
                    pending);
                continue;
            }

            if ((f & FlagHasReplayDemand) != 0 && replayDemands[idx] >= item.Demand)
            {
                flags[idx] = f;
                continue;
            }

            f |= FlagHasReplayDemand;
            flags[idx] = f;
            replayDemands[idx] = item.Demand;

            EnqueueReplayInputs(fragment, item.Demand, sanitizedMaxWorkingScale, pending);
        }

        IReadOnlySet<RenderFragmentReference> previewDropEligible = s_emptySet;
        if (anyEffectClassUse)
        {
            HashSet<RenderFragmentReference>? set = null;
            for (int i = 0; i < n; i++)
            {
                if ((flags[i] & (FlagEffectClassUse | FlagOtherUse)) == FlagEffectClassUse)
                {
                    (set ??= new HashSet<RenderFragmentReference>(ReferenceEqualityComparer.Instance))
                        .Add(graph.Fragments[i]);
                }
            }
            if (set is not null)
                previewDropEligible = set;
        }

        return new RenderMaterializationDemandResolution(
            new DenseFragmentReferenceScaleMap(graph, resultValues, flags, resultCount),
            previewDropEligible);
    }

    private sealed class DenseFragmentReferenceScaleMap : IReadOnlyDictionary<RenderFragmentReference, EffectiveScale>
    {
        public static readonly DenseFragmentReferenceScaleMap Empty = new();

        private readonly RecordedRenderGraph? _graph;
        private readonly EffectiveScale[] _values;
        private readonly byte[] _flags;
        private readonly int _count;

        private DenseFragmentReferenceScaleMap()
        {
            _values = [];
            _flags = [];
        }

        public DenseFragmentReferenceScaleMap(
            RecordedRenderGraph graph,
            EffectiveScale[] values,
            byte[] flags,
            int count)
        {
            _graph = graph;
            _values = values;
            _flags = flags;
            _count = count;
        }

        public int Count => _count;

        public EffectiveScale this[RenderFragmentReference key]
            => TryGetValue(key, out EffectiveScale value)
                ? value
                : throw new KeyNotFoundException("Fragment reference not found in materialization demands.");

        public bool ContainsKey(RenderFragmentReference key) => TryGetValue(key, out _);

        public bool TryGetValue(RenderFragmentReference key, [MaybeNullWhen(false)] out EffectiveScale value)
        {
            if (_graph is not null && key is not null && key.Id is { } id && id.RequestId == _graph.RequestId)
            {
                int idx = (int)(id.Value - 1L);
                if ((uint)idx < (uint)_values.Length
                    && (_flags[idx] & FlagHasResult) != 0
                    && ReferenceEquals(_graph.Fragments[idx], key))
                {
                    value = _values[idx];
                    return true;
                }
            }

            value = default;
            return false;
        }

        public IEnumerable<RenderFragmentReference> Keys
        {
            get
            {
                if (_graph is null)
                    yield break;
                for (int i = 0; i < _flags.Length; i++)
                {
                    if ((_flags[i] & FlagHasResult) != 0)
                        yield return _graph.Fragments[i];
                }
            }
        }

        public IEnumerable<EffectiveScale> Values
        {
            get
            {
                for (int i = 0; i < _flags.Length; i++)
                {
                    if ((_flags[i] & FlagHasResult) != 0)
                        yield return _values[i];
                }
            }
        }

        public IEnumerator<KeyValuePair<RenderFragmentReference, EffectiveScale>> GetEnumerator()
        {
            if (_graph is null)
                yield break;
            for (int i = 0; i < _flags.Length; i++)
            {
                if ((_flags[i] & FlagHasResult) != 0)
                    yield return new KeyValuePair<RenderFragmentReference, EffectiveScale>(_graph.Fragments[i], _values[i]);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public static RenderMaterializationDemandResolution Resolve(
        IReadOnlyList<RenderFragmentReference> roots,
        float outputScale,
        float maxWorkingScale,
        IReadOnlySet<RenderFragmentReference> cacheBoundaries)
    {
        ArgumentNullException.ThrowIfNull(roots);
        if (!float.IsFinite(outputScale) || outputScale <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(outputScale),
                outputScale,
                "The output density must be finite and positive.");
        }

        var result = new Dictionary<RenderFragmentReference, EffectiveScale>(
            ReferenceEqualityComparer.Instance);
        var replayDemands = new Dictionary<RenderFragmentReference, float>(
            ReferenceEqualityComparer.Instance);
        var materializedDemands = new Dictionary<RenderFragmentReference, float>(
            ReferenceEqualityComparer.Instance);
        var materializedUses = new HashSet<RenderFragmentReference>(
            ReferenceEqualityComparer.Instance);
        var effectClassUses = new HashSet<RenderFragmentReference>(
            ReferenceEqualityComparer.Instance);
        var otherUses = new HashSet<RenderFragmentReference>(
            ReferenceEqualityComparer.Instance);
        var pending = new Stack<PendingDemand>();
        float rootDemand = MathF.Min(
            outputScale,
            RenderScaleUtilities.SanitizeMaxWorkingScale(maxWorkingScale));
        for (int index = roots.Count - 1; index >= 0; index--)
        {
            pending.Push(new PendingDemand(
                roots[index],
                rootDemand,
                DemandUse.ReplayTarget,
                UseSupplyFallback: false,
                IsEffectClassConsumer: null));
        }

        while (pending.TryPop(out var item))
        {
            RenderFragmentReference fragment = item.Fragment;
            if (item.Use == DemandUse.ReplayTarget
                && cacheBoundaries.Contains(fragment))
            {
                pending.Push(new PendingDemand(
                    fragment,
                    item.Demand,
                    DemandUse.MaterializeValue,
                    item.UseSupplyFallback,
                    IsEffectClassConsumer: false));
                continue;
            }

            float demand = ResolveDemand(
                fragment,
                item.Demand,
                item.UseSupplyFallback,
                maxWorkingScale);
            bool outputDemandChanged = MergeDemand(result, fragment, demand);
            if (outputDemandChanged && materializedUses.Contains(fragment))
            {
                pending.Push(new PendingDemand(
                    fragment,
                    demand,
                    DemandUse.MaterializeValue,
                    UseSupplyFallback: false,
                    IsEffectClassConsumer: null));
            }

            if (item.Use == DemandUse.MaterializeValue)
            {
                materializedUses.Add(fragment);
                if (item.IsEffectClassConsumer is true)
                    effectClassUses.Add(fragment);
                else if (item.IsEffectClassConsumer is false)
                    otherUses.Add(fragment);
                float selectedDemand = result[fragment].Value;
                if (!MergeProcessedDemand(materializedDemands, fragment, selectedDemand))
                    continue;

                EnqueueMaterializedInputs(
                    fragment,
                    selectedDemand,
                    maxWorkingScale,
                    pending);
                continue;
            }

            if (!MergeProcessedDemand(replayDemands, fragment, item.Demand))
                continue;

            EnqueueReplayInputs(fragment, item.Demand, maxWorkingScale, pending);
        }

        effectClassUses.ExceptWith(otherUses);
        return new RenderMaterializationDemandResolution(result, effectClassUses);
    }

    private static float ResolveDemand(
        RenderFragmentReference fragment,
        float requestedDemand,
        bool useSupplyFallback,
        float maxWorkingScale)
    {
        if (!fragment.EffectiveScale.IsUnbounded)
            return fragment.EffectiveScale.Value;

        float demand = requestedDemand;
        // A target command does not provide a caller density. Preserve the effect-item
        // Layer contract by negotiating from its densest concrete child supply.
        if (useSupplyFallback && fragment.Kind == RenderFragmentKind.Layer)
        {
            foreach (RenderFragmentReference input in fragment.Inputs)
            {
                if (!input.EffectiveScale.IsUnbounded)
                    demand = MathF.Max(demand, input.EffectiveScale.Value);
            }
        }

        demand = MathF.Min(
            demand,
            RenderScaleUtilities.SanitizeMaxWorkingScale(maxWorkingScale));
        return RenderMaterializationDensityPolicy.Clamp(
            fragment,
            demand);
    }

    private static bool MergeDemand(
        IDictionary<RenderFragmentReference, EffectiveScale> demands,
        RenderFragmentReference fragment,
        float demand)
    {
        if (demands.TryGetValue(fragment, out EffectiveScale existing)
            && existing.Value >= demand)
        {
            return false;
        }

        demands[fragment] = EffectiveScale.At(demand);
        return true;
    }

    private static bool MergeProcessedDemand(
        IDictionary<RenderFragmentReference, float> demands,
        RenderFragmentReference fragment,
        float demand)
    {
        if (demands.TryGetValue(fragment, out float existing) && existing >= demand)
            return false;

        demands[fragment] = demand;
        return true;
    }

    private static void EnqueueReplayInputs(
        RenderFragmentReference fragment,
        float targetDemand,
        float maxWorkingScale,
        Stack<PendingDemand> pending)
    {
        switch (fragment.Kind)
        {
            case RenderFragmentKind.Opacity:
            case RenderFragmentKind.Blend:
            case RenderFragmentKind.TargetLayerScope:
                EnqueueInputs(fragment, targetDemand, DemandUse.ReplayTarget, pending);
                return;
            case RenderFragmentKind.RawTargetScope:
                // A raw scope's declared scale contract is the only statement of how its replayed input is
                // consumed, so its backward map always applies.
                float rawScopeInputDemand =
                    fragment.Payload is RawTargetScopeRenderFragmentPayload rawScopePayload
                        ? ResolveMappedInputDemand(
                            rawScopePayload.Description.Scale,
                            targetDemand,
                            maxWorkingScale)
                        : targetDemand;
                EnqueueInputs(fragment, rawScopeInputDemand, DemandUse.ReplayTarget, pending);
                return;
            case RenderFragmentKind.TargetScope:
                float inputDemand = ResolveTargetScopeInputDemand(fragment, targetDemand, maxWorkingScale);
                EnqueueInputs(fragment, inputDemand, DemandUse.ReplayTarget, pending);
                return;
            case RenderFragmentKind.OpacityMask:
                if (fragment.Inputs.Length > 0)
                {
                    for (int index = fragment.Inputs.Length - 1; index >= 1; index--)
                    {
                        pending.Push(new PendingDemand(
                            fragment.Inputs[index],
                            targetDemand,
                            DemandUse.MaterializeValue,
                            UseSupplyFallback: false,
                            IsEffectClassConsumer: IsEffectClassConsumer(fragment)));
                    }

                    pending.Push(new PendingDemand(
                        fragment.Inputs[0],
                        targetDemand,
                        DemandUse.ReplayTarget,
                        UseSupplyFallback: false,
                        IsEffectClassConsumer: null));
                }
                return;
            case RenderFragmentKind.TargetCommand:
                RenderInputDemandContract commandDemand =
                    fragment.Payload is TargetCommandRenderFragmentPayload commandPayload
                        ? commandPayload.Description.InputDemand
                        : default;
                for (int index = fragment.Inputs.Length - 1; index >= 0; index--)
                {
                    pending.Push(new PendingDemand(
                        fragment.Inputs[index],
                        ResolveMappedInputDemand(
                            commandDemand,
                            index,
                            targetDemand,
                            maxWorkingScale),
                        DemandUse.MaterializeValue,
                        UseSupplyFallback: true,
                        IsEffectClassConsumer: IsEffectClassConsumer(fragment)));
                }
                return;
            case RenderFragmentKind.RawTargetCommand:
                return;
            case RenderFragmentKind.ContributeValues:
                EnqueueInputs(
                    fragment,
                    targetDemand,
                    DemandUse.MaterializeValue,
                    pending,
                    IsEffectClassConsumer(fragment));
                return;
            case RenderFragmentKind.ShaderGraph:
            case RenderFragmentKind.Shader:
            case RenderFragmentKind.Geometry:
            case RenderFragmentKind.OpaqueSource:
            case RenderFragmentKind.OpaqueMap:
            case RenderFragmentKind.OpaqueCombine:
            case RenderFragmentKind.OpaqueExpand:
            case RenderFragmentKind.FilterEffectSegment:
            case RenderFragmentKind.MaterializedInput:
            case RenderFragmentKind.TargetCapture:
            case RenderFragmentKind.BuiltInBackdropCapture:
            case RenderFragmentKind.Layer:
                pending.Push(new PendingDemand(
                    fragment,
                    targetDemand,
                    DemandUse.MaterializeValue,
                    UseSupplyFallback: false,
                    IsEffectClassConsumer: false));
                return;
            default:
                throw new InvalidOperationException(
                    $"Fragment kind '{fragment.Kind}' has no replay demand rule.");
        }
    }

    private static void EnqueueMaterializedInputs(
        RenderFragmentReference fragment,
        float valueDemand,
        float maxWorkingScale,
        Stack<PendingDemand> pending)
    {
        switch (fragment.Kind)
        {
            case RenderFragmentKind.Layer:
                EnqueueInputs(fragment, valueDemand, DemandUse.ReplayTarget, pending);
                return;
            case RenderFragmentKind.TargetScope:
                float targetScopeInputDemand = ResolveTargetScopeInputDemand(fragment, valueDemand, maxWorkingScale);
                EnqueueInputs(
                    fragment,
                    targetScopeInputDemand,
                    fragment.ValueCardinality.Equals(RenderValueCardinality.Single)
                        ? DemandUse.ReplayTarget
                        : DemandUse.MaterializeValue,
                    pending);
                return;
            case RenderFragmentKind.OpaqueMap:
                OpaqueRenderDescription description =
                    ((OpaqueRenderFragmentPayload)fragment.Payload!).Description;
                float inputDemand = ResolveMappedInputDemand(
                    description.Scale,
                    valueDemand,
                    maxWorkingScale);
                EnqueueInputs(fragment, inputDemand, DemandUse.MaterializeValue, pending);
                return;
            case RenderFragmentKind.OpaqueCombine:
            case RenderFragmentKind.OpaqueExpand:
                OpaqueRenderDescription many =
                    ((OpaqueRenderFragmentPayload)fragment.Payload!).Description;
                if (many.InputDemand.IsUnchanged)
                {
                    EnqueueInputs(
                        fragment,
                        valueDemand,
                        DemandUse.MaterializeValue,
                        pending,
                        IsEffectClassConsumer(fragment));
                    return;
                }

                for (int index = fragment.Inputs.Length - 1; index >= 0; index--)
                {
                    pending.Push(new PendingDemand(
                        fragment.Inputs[index],
                        ResolveMappedInputDemand(many.InputDemand, index, valueDemand, maxWorkingScale),
                        DemandUse.MaterializeValue,
                        UseSupplyFallback: false,
                        IsEffectClassConsumer: IsEffectClassConsumer(fragment)));
                }
                return;
            case RenderFragmentKind.Shader:
                ShaderDescription shader =
                    ((ShaderRenderFragmentPayload)fragment.Payload!).Description;
                EnqueueInputs(
                    fragment,
                    ResolveMappedInputDemand(shader.InputDemand, 0, valueDemand, maxWorkingScale),
                    DemandUse.MaterializeValue,
                    pending,
                    IsEffectClassConsumer(fragment));
                return;
            case RenderFragmentKind.ShaderGraph:
                EnqueueInputs(fragment, valueDemand, DemandUse.MaterializeValue, pending, true);
                return;
            case RenderFragmentKind.Geometry:
                GeometryDescription geometry =
                    ((GeometryRenderFragmentPayload)fragment.Payload!).Description;
                EnqueueInputs(
                    fragment,
                    ResolveMappedInputDemand(geometry.InputDemand, 0, valueDemand, maxWorkingScale),
                    DemandUse.MaterializeValue,
                    pending,
                    IsEffectClassConsumer(fragment));
                return;
            case RenderFragmentKind.MaterializedInput:
            case RenderFragmentKind.TargetCapture:
            case RenderFragmentKind.BuiltInBackdropCapture:
                return;
            case RenderFragmentKind.ContributeValues:
            case RenderFragmentKind.Opacity:
            case RenderFragmentKind.Blend:
            case RenderFragmentKind.OpacityMask:
            case RenderFragmentKind.OpaqueSource:
            case RenderFragmentKind.FilterEffectSegment:
            case RenderFragmentKind.TargetLayerScope:
            case RenderFragmentKind.RawTargetScope:
            case RenderFragmentKind.TargetCommand:
            case RenderFragmentKind.RawTargetCommand:
                EnqueueInputs(
                    fragment,
                    valueDemand,
                    DemandUse.MaterializeValue,
                    pending,
                    IsEffectClassConsumer(fragment));
                return;
            default:
                throw new InvalidOperationException(
                    $"Fragment kind '{fragment.Kind}' has no materialization demand rule.");
        }
    }

    private static void EnqueueInputs(
        RenderFragmentReference fragment,
        float demand,
        DemandUse use,
        Stack<PendingDemand> pending,
        bool? isEffectClassConsumer = null)
    {
        for (int index = fragment.Inputs.Length - 1; index >= 0; index--)
        {
            pending.Push(new PendingDemand(
                fragment.Inputs[index],
                demand,
                use,
                UseSupplyFallback: false,
                IsEffectClassConsumer: isEffectClassConsumer));
        }
    }

    private static float ResolveTargetScopeInputDemand(
        RenderFragmentReference fragment,
        float demand,
        float maxWorkingScale)
    {
        TargetScopeDescription targetScope =
            ((TargetScopeRenderFragmentPayload)fragment.Payload!).Description;
        // Only a scope that says its transform is in the input's own coordinates. One defined
        // against the ambient target transform - TransformOperator.Append - has that scale carried
        // by the destination already, so pre-scaling the input would rasterize it twice as large
        // and then draw it scaled again.
        return targetScope.TransformSpace == RenderScopeTransformSpace.InputLogical
            ? ResolveMappedInputDemand(
                targetScope.Scale,
                demand,
                maxWorkingScale)
            : demand;
    }

    private static float ResolveMappedInputDemand(
        RenderInputDemandContract inputDemand,
        int inputIndex,
        float outputDemand,
        float maxWorkingScale)
        => BoundMappedInputDemand(
            inputDemand.Resolve(inputIndex, EffectiveScale.At(outputDemand)).Value,
            maxWorkingScale);

    private static float ResolveMappedInputDemand(
        RenderScaleContract scale,
        float outputDemand,
        float maxWorkingScale)
        => BoundMappedInputDemand(
            scale.MapOutputDemandToInput(EffectiveScale.At(outputDemand)).Value,
            maxWorkingScale);

    private static float BoundMappedInputDemand(float mapped, float maxWorkingScale)
    {
        // Cap amplification at the request ceiling before another map can observe it. The pending
        // input's ResolveDemand pass applies its own logical-bounds buffer budget if it materializes.
        return MathF.Min(
            mapped,
            RenderScaleUtilities.SanitizeMaxWorkingScale(maxWorkingScale));
    }

    private static bool IsEffectClassConsumer(RenderFragmentReference fragment)
        => fragment.Payload is FilterEffectSegmentRenderFragmentPayload
            or ShaderRenderFragmentPayload
            or GeometryRenderFragmentPayload
            or ShaderGraphRenderFragmentPayload;
}
