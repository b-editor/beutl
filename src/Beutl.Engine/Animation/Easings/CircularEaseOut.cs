using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.CircularEaseOut), ResourceType = typeof(GraphicsStrings))]
public sealed class CircularEaseOut : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        return MathF.Sqrt((2f - progress) * progress);
    }
}
