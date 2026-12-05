using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.HoldEasing), ResourceType = typeof(GraphicsStrings))]
public sealed class HoldEasing : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        return progress < 1f ? 0f : 1f;
    }
}
