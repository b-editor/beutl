using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.QuarticEaseOut), ResourceType = typeof(GraphicsStrings))]
public sealed class QuarticEaseOut : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        var f = progress - 1f;
        var f2 = f * f;
        return -f2 * f2 + 1f;
    }
}
