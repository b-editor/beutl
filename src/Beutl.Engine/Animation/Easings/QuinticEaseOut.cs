using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.QuinticEaseOut), ResourceType = typeof(GraphicsStrings))]
public sealed class QuinticEaseOut : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        var f = progress - 1f;
        var f2 = f * f;
        return f2 * f2 * f + 1f;
    }
}
