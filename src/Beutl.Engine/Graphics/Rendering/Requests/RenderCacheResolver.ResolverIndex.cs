using System.Collections.Immutable;
using Beutl.Media;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RenderCacheResolver
{
    private sealed class ResolverIndex
    {
        private readonly bool[] _deviceGridAffected;
        private readonly bool[] _transformDependent;
        private readonly bool[] _containsRawTargetWork;
        private readonly bool[] _hasExternalTargetDependency;
        private CandidateTopology? _topology;

        public ResolverIndex(RecordedRenderGraph graph)
        {
            Graph = graph;
            ImmutableArray<RenderFragmentReference> fragments = graph.Fragments;
            int n = fragments.Length;
            _deviceGridAffected = new bool[n];
            _transformDependent = new bool[n];
            _containsRawTargetWork = new bool[n];
            _hasExternalTargetDependency = new bool[n];

            if (n == 0)
                return;

            var hasMaskBlend = new bool[n];
            var phaseUnsafeMask = new bool[n];
            var sensitive = new bool[n];

            // Forward topological pass (0..n-1): inputs always precede their consumers.
            for (int i = 0; i < n; i++)
            {
                RenderFragmentReference f = fragments[i];
                ImmutableArray<RenderFragmentReference> inputs = f.Inputs;

                bool raw = f.Kind is RenderFragmentKind.RawTargetScope or RenderFragmentKind.RawTargetCommand
                           || (f.Kind == RenderFragmentKind.FilterEffectSegment
                               && !FilterEffectSegmentDirectReplaySupport.CanMaterialize(f));

                bool ext;
                if (f.Kind == RenderFragmentKind.Layer)
                {
                    // A finite Layer owns a fresh transparent target. Target operations below it are
                    // self-contained inputs to the resulting value, not dependencies on the caller's target token.
                    ext = false;
                }
                else
                {
                    ext = f.Kind is RenderFragmentKind.TargetCapture
                        or RenderFragmentKind.BuiltInBackdropCapture
                        or RenderFragmentKind.TargetCommand
                        or RenderFragmentKind.RawTargetCommand
                        or RenderFragmentKind.TargetLayerScope
                        or RenderFragmentKind.RawTargetScope
                        || (f.Kind == RenderFragmentKind.TargetScope
                            && ((TargetScopeRenderFragmentPayload)f.Payload!).Description.IsValueReplayMap is false);
                }

                bool maskBlend = f.Kind == RenderFragmentKind.Blend
                                 && ((BlendRenderFragmentPayload)f.Payload!).BlendMode
                                 is BlendMode.DstIn or BlendMode.SrcIn or BlendMode.DstATop;

                for (int k = 0; k < inputs.Length; k++)
                {
                    int inputIdx = checked((int)inputs[k].Id!.Value.Value - 1);
                    if (!raw && _containsRawTargetWork[inputIdx])
                        raw = true;
                    if (!ext && f.Kind != RenderFragmentKind.Layer && _hasExternalTargetDependency[inputIdx])
                        ext = true;
                    if (!maskBlend && hasMaskBlend[inputIdx])
                        maskBlend = true;
                }

                _containsRawTargetWork[i] = raw;
                _hasExternalTargetDependency[i] = ext;
                hasMaskBlend[i] = maskBlend;

                bool isPhaseUnsafe = f.Kind == RenderFragmentKind.TargetLayerScope && maskBlend;
                phaseUnsafeMask[i] = isPhaseUnsafe;
                sensitive[i] = isPhaseUnsafe || IsDeviceGridSensitive(f);
            }

            // Propagate remapping ancestors downward (reverse topological pass):
            // hasRemappedAncestor[x] is true iff some strict ancestor of x has Remapped device-grid mapping.
            var hasRemappedAncestor = new bool[n];
            var affectedDown = new bool[n];
            var affectedUp = new bool[n];
            var transformDown = new bool[n];
            var transformUp = new bool[n];

            for (int i = n - 1; i >= 0; i--)
            {
                bool remappedHereOrAbove = hasRemappedAncestor[i]
                    || RenderFragmentDeviceGrid.ResolveMapping(fragments[i]) == RenderDeviceGridMapping.Remapped;

                bool affDown = affectedDown[i] | sensitive[i];
                affectedDown[i] = affDown;

                bool trSeed = (sensitive[i] && hasRemappedAncestor[i]) || phaseUnsafeMask[i];
                bool trDown = transformDown[i] | trSeed;
                transformDown[i] = trDown;
                if (trSeed)
                    transformUp[i] = true;
                if (sensitive[i])
                    affectedUp[i] = true;

                if (remappedHereOrAbove || affDown || trDown)
                {
                    ImmutableArray<RenderFragmentReference> inputs = fragments[i].Inputs;
                    for (int k = 0; k < inputs.Length; k++)
                    {
                        int inputIdx = checked((int)inputs[k].Id!.Value.Value - 1);
                        if (remappedHereOrAbove)
                            hasRemappedAncestor[inputIdx] = true;
                        if (affDown)
                            affectedDown[inputIdx] = true;
                        if (trDown)
                            transformDown[inputIdx] = true;
                    }
                }
            }

            // Propagate upward (forward topological pass) and combine down | up.
            for (int i = 0; i < n; i++)
            {
                bool affUp = affectedUp[i];
                bool trUp = transformUp[i];
                if (!affUp || !trUp)
                {
                    ImmutableArray<RenderFragmentReference> inputs = fragments[i].Inputs;
                    for (int k = 0; k < inputs.Length; k++)
                    {
                        int inputIdx = checked((int)inputs[k].Id!.Value.Value - 1);
                        if (!affUp && affectedUp[inputIdx])
                            affUp = true;
                        if (!trUp && transformUp[inputIdx])
                            trUp = true;
                        if (affUp && trUp)
                            break;
                    }
                    affectedUp[i] = affUp;
                    transformUp[i] = trUp;
                }

                _deviceGridAffected[i] = affectedDown[i] | affUp;
                _transformDependent[i] = transformDown[i] | trUp;
            }
        }

        public RecordedRenderGraph Graph { get; }

        public bool IsDeviceGridAffected(int fragmentIndex) => _deviceGridAffected[fragmentIndex];

        public bool IsTransformDependent(int fragmentIndex) => _transformDependent[fragmentIndex];

        public bool ContainsRawTargetWork(int fragmentIndex) => _containsRawTargetWork[fragmentIndex];

        public bool HasExternalTargetDependency(int fragmentIndex) => _hasExternalTargetDependency[fragmentIndex];

        public CandidateTopology GetTopology()
            => _topology ??= BuildCandidateTopology(Graph);

        private static bool IsDeviceGridSensitive(RenderFragmentReference reference)
        {
            if (reference.Kind is RenderFragmentKind.FilterEffectSegment
                or RenderFragmentKind.Shader
                or RenderFragmentKind.ShaderGraph
                or RenderFragmentKind.Geometry)
            {
                return true;
            }

            if (reference.Payload is OpaqueRenderFragmentPayload opaque)
            {
                bool declaresPhaseDependence = opaque.Description.DeviceGridSensitivity
                                               == RenderDeviceGridSensitivity.PhaseDependent;
                bool isDrawableBrushHost = reference.Kind == RenderFragmentKind.OpaqueCombine
                                           && opaque.Description.HasDirectReplayMaterializationContract;
                if (declaresPhaseDependence || isDrawableBrushHost)
                    return true;
            }

            if (reference.Payload is TargetScopeRenderFragmentPayload scope
                && scope.Description.DeviceGridSensitivity == RenderDeviceGridSensitivity.PhaseDependent)
            {
                return true;
            }

            return false;
        }
    }
}
