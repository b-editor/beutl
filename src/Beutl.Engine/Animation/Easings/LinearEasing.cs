using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.LinearEasing), ResourceType = typeof(GraphicsStrings))]
public sealed class LinearEasing : UnitRangeEasing
{
    public override float Ease(float progress)
    {
        return progress;
    }
}
