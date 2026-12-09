using Beutl.Graphics.Rendering.Requests;

namespace Beutl.Graphics.Rendering;

internal static class RenderFragmentTargetDependency
{
    // A walk usually visits a handful of fragments, and clearing a set costs its whole capacity, so a set a long
    // walk grew is dropped rather than kept.
    private const int RecycledSetSizeLimit = 64;

    public static bool HasExternalTargetDependency(RenderFragmentReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        // The walk calls nothing that could start another walk, so one set per thread serves every call.
        HashSet<RenderFragmentReference> visited = RecordingCollectionPool<RenderFragmentReference>.RentSet();
        try
        {
            return Visit(reference, visited);
        }
        finally
        {
            RecordingCollectionPool<RenderFragmentReference>.Return(visited, RecycledSetSizeLimit, poolLimit: 1);
        }
    }

    private static bool Visit(
        RenderFragmentReference reference,
        ISet<RenderFragmentReference> visited)
    {
        if (!visited.Add(reference))
            return false;

        if (reference.Kind == RenderFragmentKind.Layer)
        {
            // A finite Layer owns a fresh transparent target. Target operations below it are
            // self-contained inputs to the resulting value, not dependencies on the caller's target token.
            return false;
        }

        if (reference.Kind is RenderFragmentKind.TargetCapture
            or RenderFragmentKind.BuiltInBackdropCapture
            or RenderFragmentKind.TargetCommand
            or RenderFragmentKind.RawTargetCommand
            or RenderFragmentKind.TargetLayerScope
            or RenderFragmentKind.RawTargetScope)
        {
            return true;
        }

        if (reference.Kind == RenderFragmentKind.TargetScope
            && ((TargetScopeRenderFragmentPayload)reference.Payload!).Description.IsValueReplayMap is false)
        {
            return true;
        }

        for (int index = 0; index < reference.Inputs.Length; index++)
        {
            if (Visit(reference.Inputs[index], visited))
                return true;
        }

        return false;
    }
}
