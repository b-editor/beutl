using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.BackEaseOut), ResourceType = typeof(GraphicsStrings))]
public sealed class BackEaseOut : Easing
{
    public override bool TryGetOutputRange(out float minimum, out float maximum)
    {
        minimum = -0.000001f;
        maximum = 1.39f;
        return true;
    }

    public override float Ease(float progress)
    {
        float p = 1f - progress;
        return 1 - p * (p * p - MathF.Sin(p * MathF.PI));
    }
}
