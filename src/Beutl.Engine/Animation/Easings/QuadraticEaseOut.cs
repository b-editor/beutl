using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.QuadraticEaseOut), ResourceType = typeof(GraphicsStrings))]
public sealed class QuadraticEaseOut : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        return -(progress * (progress - 2f));
    }
}
