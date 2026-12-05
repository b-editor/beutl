using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.ExponentialEaseOut), ResourceType = typeof(GraphicsStrings))]
public sealed class ExponentialEaseOut : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        return (progress == 1.0f) ? progress : 1f - MathF.Pow(2f, -10f * progress);
    }
}
