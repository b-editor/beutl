using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.SineEaseOut), ResourceType = typeof(GraphicsStrings))]
public sealed class SineEaseOut : UnitRangeEasing
{
    private const float HalfPI = MathF.PI / 2;

    public override float Ease(float progress)
    {
        return MathF.Sin(progress * HalfPI);
    }
}
