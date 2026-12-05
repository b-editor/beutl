using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.QuarticEaseIn), ResourceType = typeof(GraphicsStrings))]
public sealed class QuarticEaseIn : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        var p2 = progress * progress;
        return p2 * p2;
    }
}
