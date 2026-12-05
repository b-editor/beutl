using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.SineEaseIn), ResourceType = typeof(GraphicsStrings))]
public sealed class SineEaseIn : UnitRangeEasing
{
    private const float HalfPI = MathF.PI / 2;

    public override float Ease(float progress)
    {
        return MathF.Sin((progress - 1) * HalfPI) + 1;
    }
}
