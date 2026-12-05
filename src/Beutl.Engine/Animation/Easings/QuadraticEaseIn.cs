using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.QuadraticEaseIn), ResourceType = typeof(GraphicsStrings))]
public sealed class QuadraticEaseIn : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        return progress * progress;
    }
}
