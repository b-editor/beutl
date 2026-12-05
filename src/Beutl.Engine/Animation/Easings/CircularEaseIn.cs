using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.CircularEaseIn), ResourceType = typeof(GraphicsStrings))]
public sealed class CircularEaseIn : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        return 1f - MathF.Sqrt(1f - progress * progress);
    }
}
