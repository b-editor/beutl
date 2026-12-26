using SkiaSharp;

namespace Beutl.Graphics.Effects;

internal record FEItem_SKColorFilter<T>(T Data, Func<T, FilterEffectExecutor, SKColorFilter?> Factory)
    : FEItem<T>(Data, (_, rect) => rect),
        IFEItem_Skia
{
    bool IFEItem.KeepsPlacement => true;

    public bool TryTransformSamplingBounds(Rect output, out Rect input)
    {
        // A color filter is evaluated per pixel, so it never reads outside the requested region.
        input = output;
        return true;
    }

    public void Accepts(FilterEffectExecutor executor, SKImageFilterBuilder builder)
    {
        builder.AppendSKColorFilter(Data, executor, Factory);
    }

    public bool SupportsDirectReplay => false;

    public bool NeedsBoundsCoordinates => false;

    public bool NeedsOneTarget => false;

    public void AcceptsDirect(SKImageFilterBuilder builder) =>
        throw new InvalidOperationException("This color filter has no direct-replay factory.");
}
