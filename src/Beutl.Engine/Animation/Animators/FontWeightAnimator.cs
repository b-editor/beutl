using Beutl.Media;

namespace Beutl.Animation.Animators;

// A variable font has every weight between two, which FontWeight holds as a number without a name.
public sealed class FontWeightAnimator : Animator<FontWeight>
{
    // The range OpenType gives a weight; an overshooting easing goes past it.
    internal const int Minimum = 1;
    internal const int Maximum = 1000;

    public override FontWeight Interpolate(float progress, FontWeight oldValue, FontWeight newValue)
    {
        double weight = (int)oldValue + ((double)(int)newValue - (int)oldValue) * progress;
        return (FontWeight)(int)Math.Round(Math.Clamp(weight, Minimum, Maximum));
    }
}
