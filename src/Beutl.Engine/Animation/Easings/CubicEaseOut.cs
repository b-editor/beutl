using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.CubicEaseOut), ResourceType = typeof(GraphicsStrings))]
public sealed class CubicEaseOut : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        var f = progress - 1f;
        return f * f * f + 1f;
    }
}
