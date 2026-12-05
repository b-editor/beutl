using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

[Display(Name = nameof(GraphicsStrings.BounceEaseIn), ResourceType = typeof(GraphicsStrings))]
public sealed class BounceEaseIn : Easing
{
    public override bool TryGetOutputRange(out float minimum, out float maximum)
    {
        minimum = -0.000001f;
        maximum = 1.000001f;
        return true;
    }

    public override float Ease(float progress)
    {
        return 1 - BounceEaseOut.Evaluate(1 - progress);
    }
}
