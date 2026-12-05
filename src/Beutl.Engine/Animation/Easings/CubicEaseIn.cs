using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.CubicEaseIn), ResourceType = typeof(GraphicsStrings))]
public sealed class CubicEaseIn : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        return progress * progress * progress;
    }
}
