using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Beutl.Graphics.Effects;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RenderRequestExecutor
{
    private sealed partial class RenderRequestExecutionState
    {
        private IReadOnlyList<MaterializedRenderValue> Materialize(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale = null
        )
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (fragment.EffectiveScale.IsUnbounded)
            {
                if (!_materializationDemands.TryGetValue(fragment, out EffectiveScale demand))
                {
                    throw new InvalidOperationException(
                        "An executable fragment is not reachable from the request publication roots."
                    );
                }

                if (requestedScale is { } callerRequest)
                {
                    float callerDensity = MathF.Min(
                        callerRequest.Value,
                        RenderScaleUtilities.SanitizeMaxWorkingScale(_options.MaxWorkingScale)
                    );
                    callerDensity = RenderMaterializationDensityPolicy.Clamp(fragment, callerDensity);
                    if (callerDensity > demand.Value)
                    {
                        throw new InvalidOperationException(
                            "The compiled materialization demand does not cover its contextual caller."
                        );
                    }
                }

                requestedScale = demand;
            }

            return MaterializeCore(fragment, currentTarget, requestedScale);
        }

        private IReadOnlyList<MaterializedRenderValue> MaterializeCore(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale = null
        )
        {
            if (_values.TryGetValue(fragment, out IReadOnlyList<MaterializedRenderValue>? cached))
                return cached;

            IReadOnlyList<MaterializedRenderValue> result;
            bool cacheHit = TryMaterializeCacheHit(fragment, out IReadOnlyList<MaterializedRenderValue>? hitValues);
            if (cacheHit)
            {
                result = hitValues!;
            }
            else
            {
                result = ExecuteFragment(fragment, currentTarget, requestedScale);
                // A hit was compared with its identity's density when it was taken.
                if (RenderPlanExecutionCrossCheck.IsEnabled)
                    CrossCheckPlannedDensity(fragment, result);
            }
            StageCacheCaptures(fragment, result);
            _values.Add(fragment, result);
            AddValueReferences(result);
            if (fragment.Kind == RenderFragmentKind.ContributeValues && !cacheHit)
                CompleteFragmentUse(fragment.Inputs.Single());
            return result;
        }

        // The comparison the node cache makes, for every value. Outputs that choose their own densities have no one
        // planned density, a contribution's values are its input's, and the others below are decided while executing.
        private void CrossCheckPlannedDensity(
            RenderFragmentReference fragment,
            IReadOnlyList<MaterializedRenderValue> values
        )
        {
            if (
                fragment.SupportsIndependentOutputDensities
                || fragment.Kind == RenderFragmentKind.ContributeValues
                // A capture takes its target's density.
                || fragment.Kind is RenderFragmentKind.TargetCapture or RenderFragmentKind.BuiltInBackdropCapture
                || fragment.Payload is FilterEffectSegmentRenderFragmentPayload { FitsTargetsWhileExecuting: true }
                || !_materializationDemands.TryGetValue(fragment, out EffectiveScale demand)
            )
            {
                return;
            }

            float planned = RenderMaterializationDensityPolicy.Clamp(fragment, demand.Value, _regions);
            foreach (MaterializedRenderValue value in values)
            {
                float density = value.EffectiveScale.Value;
                if (
                    !MatchesPlannedDensity(density, planned) && !IsSlightlyShortOfAGraphPlan(fragment, density, planned)
                )
                {
                    throw new InvalidOperationException(
                        $"A '{fragment.Kind}' value was materialized at density {density:R}, "
                            + $"not the planned {planned:R} (bounds {value.Bounds})."
                    );
                }
            }
        }

        // #6065: a graph is planned at grid offset zero and an estimated source size, so at a budget the executor goes
        // lower by what the estimate misses, under a tenth of a percent.
        private static bool IsSlightlyShortOfAGraphPlan(
            RenderFragmentReference fragment,
            float density,
            float planned
        ) => fragment.Kind == RenderFragmentKind.ShaderGraph && density < planned && density >= planned * 0.999f;

        private IReadOnlyList<MaterializedRenderValue> ExecuteFragment(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale
        )
        {
            if (_executionPlan.TryGetMembership(_graph, fragment, out ExecutionIslandMembership membership))
            {
                ExecutionIsland island = _executionLedger.Begin(membership);
                IReadOnlyList<MaterializedRenderValue> values = membership.Island.ShaderRun is { } run
                    ? ExecuteCompiledShaderRun(run, currentTarget, requestedScale)
                    : MaterializePlannedFragment(fragment, currentTarget, requestedScale);
                _executionLedger.Complete(island);
                return values;
            }

            return fragment.Kind switch
            {
                RenderFragmentKind.MaterializedInput => MaterializeExternal(fragment),
                RenderFragmentKind.ContributeValues => MaterializeSingleInput(fragment, currentTarget),
                _ => throw new InvalidOperationException(
                    $"Executable fragment '{fragment.Kind}' is not assigned to an execution island."
                ),
            };
        }

        private IReadOnlyList<MaterializedRenderValue> MaterializePlannedFragment(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale
        ) =>
            fragment.Kind switch
            {
                RenderFragmentKind.OpaqueSource
                or RenderFragmentKind.OpaqueMap
                or RenderFragmentKind.OpaqueCombine
                or RenderFragmentKind.OpaqueExpand => ExecuteOpaque(fragment, currentTarget, requestedScale),
                RenderFragmentKind.FilterEffectSegment => ExecuteEffectItem(fragment, currentTarget, requestedScale),
                RenderFragmentKind.Shader => ExecuteShader(fragment, currentTarget, requestedScale),
                RenderFragmentKind.ShaderGraph => ExecuteShaderGraph(fragment, currentTarget, requestedScale),
                RenderFragmentKind.Geometry => ExecuteGeometry(fragment, currentTarget, requestedScale),
                RenderFragmentKind.Opacity or RenderFragmentKind.OpacityMask => MaterializeOpacityComposite(
                    fragment,
                    currentTarget,
                    requestedScale
                ),
                RenderFragmentKind.Layer => MaterializeLayer(fragment, currentTarget, requestedScale),
                RenderFragmentKind.TargetCapture or RenderFragmentKind.BuiltInBackdropCapture => CaptureTarget(
                    fragment,
                    currentTarget
                ),
                RenderFragmentKind.TargetScope
                    when ((TargetScopeRenderFragmentPayload)fragment.Payload!).Description.IsValueReplayMap =>
                    MaterializeValueReplayMap(fragment, currentTarget, requestedScale),
                _ => throw new NotSupportedException(
                    $"The planned fragment '{fragment.Kind}' cannot be materialized as a value."
                ),
            };

        private IReadOnlyList<MaterializedRenderValue> MaterializeSingleInput(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale = null
        )
        {
            if (fragment.Inputs.Length != 1)
                throw new InvalidOperationException("A unary recorded fragment requires exactly one input.");
            return Materialize(fragment.Inputs[0], currentTarget, requestedScale);
        }

        // Replay can paint straight into a new surface without creating a value for the child.
        private static TextPartTag? GetReplayTextPart(RenderFragmentReference fragment)
        {
            while (fragment.ValueCardinality.Equals(RenderValueCardinality.Single))
            {
                switch (fragment.Kind)
                {
                    case RenderFragmentKind.OpaqueSource:
                        return ((OpaqueRenderFragmentPayload)fragment.Payload!).TextPart;
                    case RenderFragmentKind.Layer:
                        return TextPartTag.GetCommon(fragment.Inputs, GetReplayTextPart);
                    case RenderFragmentKind.TargetScope
                        when fragment.Payload
                            is TargetScopeRenderFragmentPayload { Description.IsValueReplayMap: true }:
                    case RenderFragmentKind.FilterEffectSegment
                        when fragment.Inputs.Length == 1
                            && fragment.Payload
                                is FilterEffectSegmentRenderFragmentPayload { HasImperativeItem: false }:
                    case RenderFragmentKind.ContributeValues:
                    case RenderFragmentKind.Opacity:
                    case RenderFragmentKind.Blend:
                    case RenderFragmentKind.OpacityMask:
                    case RenderFragmentKind.Shader:
                    case RenderFragmentKind.ShaderGraph:
                    case RenderFragmentKind.Geometry:
                        fragment = fragment.Inputs[0];
                        break;
                    default:
                        return null;
                }
            }

            return null;
        }
    }
}
