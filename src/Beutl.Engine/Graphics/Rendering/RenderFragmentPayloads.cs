using System.Collections.Immutable;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Media;

namespace Beutl.Graphics.Rendering;

internal sealed record OpacityRenderFragmentPayload(
    float Opacity,
    ShaderDescription FusionDescription);

internal sealed record BlendRenderFragmentPayload(BlendMode BlendMode);

internal sealed record OpacityMaskRenderFragmentPayload(
    RenderResource<Brush.Resource> Mask,
    Rect BrushBounds,
    bool Invert);

internal sealed record ShaderRenderFragmentPayload(
    ShaderDescription Description,
    FilterEffectWorkingScalePolicy? WorkingScalePolicy = null);

internal sealed record ShaderGraphRenderFragmentPayload(
    ShaderGraphDescription Description,
    FilterEffectWorkingScalePolicy? WorkingScalePolicy = null)
{
    /// <summary>The density <paramref name="input"/> is materialized at for a graph running at <paramref name="density"/>.</summary>
    public static float InputDensity(RenderFragmentReference input, float density)
        => input.EffectiveScale.IsUnbounded ? density : input.EffectiveScale.Value;

    /// <summary>Lowers <paramref name="density"/> until the graph's allocations for <paramref name="input"/> fit.</summary>
    /// <param name="required">The part of the output a request needs, or an empty rectangle while that is not known.</param>
    public float ClampDensity(RenderFragmentReference input, float density, Rect required, EffectiveScale? sourceSupply = null)
        => ClampDensity(Description, input.Bounds, sourceSupply ?? input.EffectiveScale, density, required);

    private static float ClampDensity(ShaderGraphDescription description, Rect inputBounds, EffectiveScale sourceSupply,
        float density, Rect required)
        => description.ClampWorkingScale(inputBounds, density, default,
            sourceSize: PixelRect.FromRect(inputBounds, sourceSupply.IsUnbounded ? density : sourceSupply.Value).Size,
            required: required);

    /// <summary>The density a graph is planned at, before a request says which part of its output it needs.</summary>
    /// <remarks>The output's complete bounds set no limit: it goes into a target of what the request needs, and
    /// <see cref="ClampDensity(RenderFragmentReference, float, Rect)"/> holds the graph's allocations to their budgets.</remarks>
    public static EffectiveScale ResolvePlannedScale(ShaderGraphDescription description, FilterEffectWorkingScalePolicy? policy,
        IReadOnlyList<RenderFragmentReference> inputs, float outputScale, float maxWorkingScale,
        Func<RenderFragmentReference, EffectiveScale>? resolveSupply = null)
    {
        EffectiveScale[] supplies = inputs.SelectToArray(resolveSupply ?? (static input => input.EffectiveScale));
        float density = policy is { } declared
            ? declared.Resolve(supplies, inputs.SelectToArray(input => description.AcceptsPartialSource ? default : input.Bounds),
                [default(Rect)], outputScale, maxWorkingScale).Value
            : RenderScaleUtilities.ResolveWorkingScale(supplies, outputScale, maxWorkingScale);
        return EffectiveScale.At(ClampDensity(description, inputs[0].Bounds, supplies[0], density, Rect.Empty));
    }
}

internal sealed record GeometryRenderFragmentPayload(
    GeometryDescription Description,
    FilterEffectWorkingScalePolicy? WorkingScalePolicy = null);

internal sealed record OpaqueRenderFragmentPayload(
    OpaqueRenderTopology Topology,
    OpaqueRenderDescription Description,
    IReadOnlyList<RenderInputReadback> InputReadbacks,
    TextPartTag? TextPart = null);

internal sealed record FilterEffectSegmentRenderFragmentPayload(
    RenderResource<FilterEffectContext> Context,
    ImmutableArray<IFEItem> BoundsItems,
    FilterEffectWorkingScalePolicy? WorkingScalePolicy,
    int StreamInputCount)
{
    /// <summary>Whether the segment runs an imperative effect callback.</summary>
    public bool HasImperativeItem => AnyCustom(static _ => true);

    // A callback makes its own targets, and an item that needs one target combines what is there, which can need a
    // lower density than the plan knows of.
    public bool FitsTargetsWhileExecuting
        => HasImperativeItem
           || (!BoundsItems.IsDefaultOrEmpty
               && BoundsItems.Any(static item => item is IFEItem_DeferredBounds or IFEItem_Skia { NeedsOneTarget: true }));

    /// <summary>
    /// Whether an imperative effect callback in the segment declares where it reads, so that the segment can be handed
    /// only the part of each value a request needs.
    /// </summary>
    public bool HasCallbackFootprint => AnyCustom(static custom => custom.DeclaresSamplingBounds);

    /// <summary>
    /// Whether every imperative effect callback in the segment declares where it reads, so that the segment does nothing but
    /// produce its output and need not run when none of that is needed.
    /// </summary>
    public bool OnlyProducesOutput
        => HasCallbackFootprint && !AnyCustom(static custom => !custom.DeclaresSamplingBounds);

    /// <summary>
    /// Whether the segment can be handed only the part of each value a request needs past what Skia filters read: through
    /// a callback that declares where it reads, or a shader graph at its start that finds its source's pixels through
    /// frames.
    /// </summary>
    /// <remarks>
    /// Such a segment depends on all of its stream's values even where it reads little of them. A callback counts its
    /// targets, and a group's shader graph resolves its origin in the bounds of all of them.
    /// </remarks>
    public bool TakesParts
        => HasCallbackFootprint
           || (!BoundsItems.IsDefaultOrEmpty
               && BoundsItems[0] is FEItem_ShaderGraph { Description.AcceptsPartialSource: true });

    /// <summary>
    /// Whether the segment runs an imperative effect callback that lays out its targets in whole device pixels from
    /// where its content sits, so the executor strips the sub-pixel phase of the ambient device grid for it and its
    /// nested input frames.
    /// </summary>
    /// <remarks>
    /// A callback recorded with <see cref="CustomFilterEffectOptions.KeepsPlacement"/> leaves its content where it is,
    /// so a segment that runs only those keeps the phase, and the content stays where it is drawn without the effect.
    /// </remarks>
    public bool StripsDeviceGridPhase
        => AnyCustom(static custom => !custom.Options.HasFlag(CustomFilterEffectOptions.KeepsPlacement));

    public bool SupportsDirectReplay => !EffectItemSamplingSupport.RequiresCoverage(StreamInputCount, BoundsItems);

    /// <summary>
    /// Whether what the segment leaves follows from its inputs and its recorded items alone: every callback in it
    /// declares <see cref="CustomFilterEffectOptions.ReusesWorkForUnchangedInput"/>.
    /// </summary>
    public bool FollowsFromItems
        => !AnyCustom(static custom => !custom.Options.HasFlag(CustomFilterEffectOptions.ReusesWorkForUnchangedInput));

    // ImmutableArray's own enumerator is a struct; Enumerable.Any would box it.
    private bool AnyCustom(Func<IFEItem_Custom, bool> predicate)
    {
        if (BoundsItems.IsDefaultOrEmpty)
            return false;

        foreach (IFEItem item in BoundsItems)
        {
            if (item is IFEItem_Custom custom && predicate(custom))
                return true;
        }

        return false;
    }
}

internal sealed record MaterializedInputRenderFragmentPayload(
    MaterializedInputDescription Description);

internal sealed record TargetCaptureRenderFragmentPayload(
    TargetCaptureDescription Description);

internal sealed record LayerRenderFragmentPayload(
    Rect? Domain, bool DomainIsQueryFootprint = false, RenderHitTestContract? HitTest = null);

internal sealed record TargetLayerScopeRenderFragmentPayload(
    TargetRegion Region, bool ContributesToBackdrop = true, bool PreservesTargetClear = false);

internal sealed record TargetScopeRenderFragmentPayload(
    TargetScopeDescription Description);

internal sealed record RawTargetScopeRenderFragmentPayload(
    RawTargetScopeDescription Description);

internal sealed record RawTargetCommandRenderFragmentPayload(
    RawTargetCommandDescription Description);

internal sealed record TargetCommandRenderFragmentPayload(
    TargetCommandDescription Description,
    IReadOnlyList<RenderInputReadback> InputReadbacks,
    bool ClearsTarget = false);

internal sealed record BuiltInBackdropCaptureRenderFragmentPayload(
    TargetCaptureDescription Description,
    IBuiltInBackdropCaptureSink Identity);
