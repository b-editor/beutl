using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;

namespace Beutl.ProjectSystem;

// Local paint inputs share their owner's clock. Presenters are skipped because they
// name an object that belongs to another element.
internal static class PaintInputs
{
    public static IEnumerable<EngineObject> Children(EngineObject owner)
    {
        if (owner is Drawable { FilterEffect.HasExpression: false, FilterEffect.Value: { } effect } && !IsPresenter(effect))
            yield return effect;

        if (owner is FilterEffect filter and not FilterEffectPresenter and not DelayAnimationEffect { Effect.HasExpression: true })
            foreach (var nested in filter.GetNestedEffects())
                if (!IsPresenter(nested)) yield return nested;

        switch (owner)
        {
            case Shape shape:
                if (!shape.Fill.HasExpression && shape.Fill.Value is { } fill && !IsPresenter(fill)) yield return fill;
                if (!shape.Pen.HasExpression && shape.Pen.Value is { } outline && !IsPresenter(outline)) yield return outline;
                break;
            case TextBlock text:
                if (!text.Fill.HasExpression && text.Fill.Value is { } textFill && !IsPresenter(textFill)) yield return textFill;
                if (!text.Pen.HasExpression && text.Pen.Value is { } textPen && !IsPresenter(textPen)) yield return textPen;
                break;
            case AudioVisualizerDrawable { Fill.HasExpression: false, Fill.Value: { } visualizerFill } when !IsPresenter(visualizerFill):
                yield return visualizerFill;
                break;
            case BlendEffect { Brush.HasExpression: false, Brush.Value: { } blend } when !IsPresenter(blend):
                yield return blend;
                break;
            case FlatShadow { Brush.HasExpression: false, Brush.Value: { } shadow } when !IsPresenter(shadow):
                yield return shadow;
                break;
            case DisplacementMapEffect { DisplacementMap.HasExpression: false, DisplacementMap.Value: { } map } when !IsPresenter(map):
                yield return map;
                break;
            case StrokeEffect { Pen.HasExpression: false, Pen.Value: { } stroke }:
                yield return stroke;
                break;
            case Pen { Brush.HasExpression: false, Brush.Value: { } brush } when !IsPresenter(brush):
                yield return brush;
                break;
            case DrawableBrush { Drawable.HasExpression: false, Drawable.Value: { } drawable } when !IsPresenter(drawable):
                yield return drawable;
                break;
        }
    }

    // Presenters name another element's object. Splits, slips, rolls, slides and
    // geometry must not walk or constrain through them.
    internal static bool IsPresenter(EngineObject obj)
        => obj is BrushPresenter or FilterEffectPresenter or DrawablePresenter;
}
