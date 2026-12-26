namespace Beutl.Graphics.Rendering.Requests;

/// <summary>
/// The work in a recorded value that its recording does not determine: what the render cache bypasses, and what a custom
/// effect's input identity cannot vouch for.
/// </summary>
internal static class RenderFragmentTargetDependencies
{
    /// <summary>
    /// Whether <paramref name="fragment"/> is raw target work: a raw target scope or command, or an effect segment that
    /// runs callbacks rather than Skia filters alone.
    /// </summary>
    public static bool IsRawTargetWork(RenderFragmentReference fragment) =>
        fragment.Kind is RenderFragmentKind.RawTargetScope or RenderFragmentKind.RawTargetCommand
        || (
            fragment.Kind == RenderFragmentKind.FilterEffectSegment
            && !FilterEffectSegmentDirectReplaySupport.CanMaterialize(fragment)
        );

    /// <summary>
    /// Whether <paramref name="fragment"/> reads or writes the target it is drawn into, so that what it gives depends on
    /// what was drawn there before it.
    /// </summary>
    /// <remarks>A finite layer owns a fresh target, so this does not reach through one.</remarks>
    public static bool DependsOnTarget(RenderFragmentReference fragment) =>
        fragment.Kind
            is RenderFragmentKind.TargetCapture
                or RenderFragmentKind.BuiltInBackdropCapture
                or RenderFragmentKind.TargetCommand
                or RenderFragmentKind.RawTargetCommand
                or RenderFragmentKind.TargetLayerScope
                or RenderFragmentKind.RawTargetScope
        || (
            fragment.Kind == RenderFragmentKind.TargetScope
            && ((TargetScopeRenderFragmentPayload)fragment.Payload!).Description.IsValueReplayMap is false
        );

    /// <summary>
    /// Whether the recording alone determines <paramref name="value"/>'s pixels at a placement: it holds no fragment
    /// marked <see cref="RenderFragmentReference.IsUndetermined"/>, no raw target work but effect segments whose
    /// callbacks all follow from their items (<see cref="FilterEffectSegmentRenderFragmentPayload.FollowsFromItems"/>),
    /// and, outside a layer of its own, no work that depends on its target.
    /// </summary>
    public static bool IsDeterminedByRecording(RenderFragmentReference value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var pending = new Stack<(RenderFragmentReference Fragment, bool InLayer)>();
        var visited = new HashSet<(RenderFragmentReference, bool)>();
        pending.Push((value, false));
        while (pending.TryPop(out (RenderFragmentReference Fragment, bool InLayer) entry))
        {
            if (!visited.Add(entry))
                continue;

            (RenderFragmentReference fragment, bool inLayer) = entry;
            if (
                fragment.IsUndetermined
                || (
                    IsRawTargetWork(fragment)
                    && fragment.Payload is not FilterEffectSegmentRenderFragmentPayload { FollowsFromItems: true }
                )
            )
            {
                return false;
            }

            bool isLayer = fragment.Kind == RenderFragmentKind.Layer;
            if (!inLayer && !isLayer && DependsOnTarget(fragment))
                return false;

            foreach (RenderFragmentReference input in fragment.Inputs)
                pending.Push((input, inLayer || isLayer));
        }

        return true;
    }
}
