using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.SineEaseInOut), ResourceType = typeof(GraphicsStrings))]
public sealed class SineEaseInOut : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        return 0.5f * (1f - MathF.Cos(progress * MathF.PI));
    }
}
