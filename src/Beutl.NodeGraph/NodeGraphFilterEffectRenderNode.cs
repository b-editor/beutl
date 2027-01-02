using Beutl.Composition;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;

namespace Beutl.NodeGraph;

// Snapshot output nodes are disposed by the next build, so ChildNodes must not retain them.
// Revalidation and caching stop here; Resource.Reconcile keeps this node uncached by bumping Version each build.
internal class NodeGraphFilterEffectRenderNode(NodeGraphFilterEffect.Resource resource) : FilterEffectRenderNode(resource)
{
    private static readonly IEqualityComparer<RenderNode> s_renderNodeReferenceComparer =
        ReferenceEqualityComparer.Instance;
    private readonly CompositionContext _compositionContext = new(MediaTime.Zero);

    private NodeGraphFilterEffect.Resource? GraphResource => FilterEffect?.Resource as NodeGraphFilterEffect.Resource;

    public override void Process(RenderNodeContext context)
    {
        NodeGraphFilterEffect.Resource? graphResource = GraphResource;
        var model = graphResource?.Model;
        if (graphResource == null || !graphResource.IsEnabled || model == null)
        {
            context.PassThrough();
            return;
        }

        FilterEffectInputRenderNode? inputFacade = FindInputFacade(model, graphResource, out bool inputHasMultipleConsumers);
        if (inputFacade == null)
        {
            context.PassThrough();
            return;
        }

        using (FilterEffectInputBinding binding = inputFacade.Bind(context))
        {
            if (inputHasMultipleConsumers)
                binding.PrepareInputForFanOut();
            if (graphResource.EvaluationContext is { } evaluationContext)
            {
                _compositionContext.InheritFrom(evaluationContext);
            }
            else
            {
                _compositionContext.DisplayTime = null;
                _compositionContext.StandInTimeOffset = null;
                _compositionContext.Conditions = CompositionConditions.Default;
            }

            _compositionContext.Time = graphResource.LastTime;
            _compositionContext.DisableResourceShare = graphResource.DisableResourceShare;
            _compositionContext.Conditions = _compositionContext.Conditions with
            {
                PreferProxy = graphResource.PreferProxy,
                PreferredProxyPreset = graphResource.PreferredProxyPreset,
                TargetDomain = context.TargetDomain,
            };
            // The graph runs after the evaluation that built it, on the path of scenes that were being drawn there, so a
            // Scene node in it shows its own scene once, as a scene reference in the frame does.
            using (SceneDrawable.ResumeScenePath(graphResource.ScenePath))
            {
                graphResource.Snapshot.Evaluate(_compositionContext);
            }

            var outputRenderNodes = new List<RenderNode>();
            graphResource.Snapshot.CollectOutputRenderNodes(model, outputRenderNodes);
            if (context is { Intent: RenderIntent.Preview, Purpose: RenderRequestPurpose.Frame }
                && graphResource.GetOriginal() is { } graph)
            {
                EffectEditingPlacement.ObserveGraphOutputs(graph, outputRenderNodes);
            }
            if (outputRenderNodes.Count == 0)
            {
                context.PublishRange(binding.RecordSubtreeForPublication(inputFacade));
            }
            else
            {
                foreach (IGrouping<RenderNode, RenderNode> repeated in outputRenderNodes
                             .GroupBy(static node => node, s_renderNodeReferenceComparer)
                             .Where(static group => group.Skip(1).Any()))
                {
                    binding.EnsureFanOutSafe(repeated.Key);
                }

                foreach (RenderNode outputNode in outputRenderNodes)
                {
                    context.PublishRange(binding.RecordSubtreeForPublication(outputNode));
                }
            }

            binding.PublishDeferredPreviews();
        }
    }

    private static FilterEffectInputRenderNode? FindInputFacade(
        GraphModel model,
        NodeGraphFilterEffect.Resource graphResource,
        out bool inputHasMultipleConsumers)
    {
        inputHasMultipleConsumers = false;
        foreach (var node in model.Nodes)
        {
            if (node is FilterEffectInputNode inputNode)
            {
                int slotIndex = graphResource.Snapshot.FindSlotIndex(node);
                if (slotIndex < 0) continue;
                var resource = graphResource.Snapshot.GetResource(slotIndex);
                if (resource is FilterEffectInputNode.Resource inputResource)
                {
                    // A connection that becomes an image wire can be read by any number of pictures past it.
                    inputHasMultipleConsumers = inputNode.Output.Connections.Count > 1
                        || inputNode.Output.Connections.Any(static connection =>
                            connection.Value?.Input.Value.Value is IInputPort { AssociatedType: { } type } && type != typeof(RenderNode));
                    return inputResource.InputFacade;
                }
            }
        }

        return null;
    }
}
