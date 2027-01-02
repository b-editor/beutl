using Beutl.Graphics.Effects;

namespace Beutl.Graphics.Rendering.Requests;

/// <summary>Resolves the bounds of the group of values a shader graph runs over from what the request recorded.</summary>
/// <remarks>
/// A graph with an origin finds it in the bounds of all of its values. The values that reach it do not tell them once its
/// input holds only what a request needs, because a value that nothing is needed of is left out.
/// </remarks>
internal static class ShaderGraphGroup
{
    /// <summary>Resolves the complete bounds of all of the values of <paramref name="input"/>.</summary>
    /// <returns>
    /// <see langword="false"/> when <paramref name="input"/> stands for a single value, which always reaches the graph, or when
    /// only running it tells which values it has and where they lie, as after a custom effect.
    /// </returns>
    public static bool TryResolveBounds(RenderFragmentReference input, out Rect bounds)
    {
        bounds = default;
        if (input.ValueCardinality.Maximum == 1)
            return false;

        var values = new List<Rect>();
        if (!TryAppendValues(input, values) || values.Count == 0)
            return false;

        bounds = Union(values);
        return true;
    }

    private static bool TryAppendValues(RenderFragmentReference reference, List<Rect> values)
    {
        if (reference.ValueCardinality.Maximum == 1)
        {
            if (!RenderRectValidation.IsFiniteNonNegative(reference.Bounds))
                return false;

            values.Add(reference.Bounds);
            return true;
        }

        switch (reference.Payload)
        {
            case FilterEffectSegmentRenderFragmentPayload segment when !segment.BoundsItems.IsDefaultOrEmpty:
                for (int index = 0; index < segment.StreamInputCount; index++)
                {
                    if (!TryAppendValues(reference.Inputs[index], values))
                        return false;
                }

                foreach (IFEItem item in segment.BoundsItems)
                {
                    if (!TryTransform(item, values))
                        return false;
                }

                return true;
            case ShaderGraphRenderFragmentPayload graph:
                return TryAppendValues(reference.Inputs[0], values)
                       && TryTransform(values, graph.Description.TransformBounds);
            case ShaderRenderFragmentPayload shader:
                return TryAppendValues(reference.Inputs[0], values)
                       && TryTransform(values, (value, _) => shader.Description.Bounds.TransformBounds(value));
            default:
                return false;
        }
    }

    private static bool TryTransform(IFEItem item, List<Rect> values)
        => item switch
        {
            // Its matrix depends on the targets it finds.
            IFEItem_DeferredBounds => false,
            FEItem_ShaderGraph graph => TryTransform(values, graph.Description.TransformBounds),
            IFEItem_Skia { NeedsOneTarget: false } skia => TryTransform(values, (value, _) => skia.TransformBounds(value)),
            _ => false,
        };

    private static bool TryTransform(List<Rect> values, Func<Rect, Rect?, Rect> transform)
    {
        Rect group = Union(values);
        for (int index = 0; index < values.Count; index++)
        {
            Rect value = transform(values[index], group);
            if (!RenderRectValidation.IsFiniteNonNegative(value))
                return false;

            values[index] = value;
        }

        return true;
    }

    private static Rect Union(List<Rect> values)
    {
        Rect result = default;
        foreach (Rect value in values)
            result = result.Union(value);
        return result;
    }
}
