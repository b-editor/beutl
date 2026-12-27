using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;

namespace Beutl.ProjectSystem;

// Local paint inputs share their owner's clock. Presenters are leaves here; only
// callers measuring playback may additionally follow their references.
internal static class PaintInputs
{
    public static IEnumerable<EngineObject> Children(EngineObject owner, bool forResize = false)
    {
        if (owner is Drawable { FilterEffect.HasExpression: false, FilterEffect.Value: { } effect })
            yield return effect;

        if (owner is FilterEffect filter and not FilterEffectPresenter and not DelayAnimationEffect { Effect.HasExpression: true })
            foreach (var nested in filter.GetNestedEffects()) yield return nested;

        switch (owner)
        {
            case Shape shape:
                if (!shape.Fill.HasExpression && shape.Fill.Value is { } fill) yield return fill;
                if (!shape.Pen.HasExpression && shape.Pen.Value is { } outline) yield return outline;
                break;
            case TextBlock text:
                if (!text.Fill.HasExpression && text.Fill.Value is { } textFill) yield return textFill;
                if (!text.Pen.HasExpression && text.Pen.Value is { } textPen) yield return textPen;
                break;
            case AudioVisualizerDrawable { Fill.HasExpression: false, Fill.Value: { } visualizerFill }:
                yield return visualizerFill;
                break;
            case BlendEffect { Brush.HasExpression: false, Brush.Value: { } blend }:
                yield return blend;
                break;
            case FlatShadow { Brush.HasExpression: false, Brush.Value: { } shadow }:
                yield return shadow;
                break;
            case DisplacementMapEffect { DisplacementMap.HasExpression: false, DisplacementMap.Value: { } map } displacement:
                if (!forResize || displacement.MapSource.HasExpression || displacement.MapSource.Value == DisplacementMapSource.Brush)
                    yield return map;
                break;
            case StrokeEffect { Pen.HasExpression: false, Pen.Value: { } stroke }:
                yield return stroke;
                break;
            case Pen { Brush.HasExpression: false, Brush.Value: { } brush }:
                yield return brush;
                break;
            case DrawableBrush { Drawable.HasExpression: false, Drawable.Value: { } drawable }:
                yield return drawable;
                break;
        }
    }
}
