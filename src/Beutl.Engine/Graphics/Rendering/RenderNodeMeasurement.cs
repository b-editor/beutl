namespace Beutl.Graphics.Rendering;

public readonly record struct RenderNodeMeasurement(
    Rect OutputBounds,
    Rect QueryBounds,
    EffectiveScale EffectiveScale,
    RenderValueCardinality ValueCardinality,
    bool HasFragments,
    bool HasContributingValues,
    bool HasTargetEffects
)
{
    // Such an effect uses the owning target for allocation. Its pixels can occupy a much smaller area.
    internal bool HasUnknownEffectBounds { get; init; }
}
