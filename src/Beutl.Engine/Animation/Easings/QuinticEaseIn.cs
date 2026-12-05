using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.QuinticEaseIn), ResourceType = typeof(GraphicsStrings))]
public sealed class QuinticEaseIn : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        var p2 = progress * progress;
        return p2 * p2 * progress;
    }
}
