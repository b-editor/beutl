using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Engine;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// The volume of the sounds that an element has.
internal static class SoundVolume
{
    // Those whose volume is that of the element. A group takes in all sounds before it, and has a volume of its own.
    public static IEnumerable<Sound> SoundsOf(Element element)
    {
        Sound[] sounds = [.. element.Objects.OfType<Sound>().Where(sound => sound.IsEnabled.Value)];
        return sounds.Skip(Array.FindLastIndex(sounds, sound => sound is SoundGroup));
    }

    // An expression has no value to change.
    public static bool CanScale(Element element)
        => SoundsOf(element).Any() && SoundsOf(element).All(sound => sound.Gain.Expression is null || HasKeyFrames(sound));

    public static void Scale(Element element, double ratio)
    {
        foreach (Sound sound in SoundsOf(element)) Scale(sound, ratio);
    }

    // Keyframes keep their relation to each other.
    public static void Scale(Sound sound, double ratio)
    {
        if (!HasKeyFrames(sound))
        {
            sound.Gain.Value = Round(sound.Gain.Value * ratio);
            return;
        }

        foreach (KeyFrame<float> keyFrame in ((IKeyFrameAnimation)sound.Gain.GetKeyFrameAnimation()!).KeyFrames.OfType<KeyFrame<float>>())
            keyFrame.Value.Value = (float)(keyFrame.Value.Value * ratio);
    }

    public static bool HasEffects(Element element) => SoundsOf(element).Any(sound => sound.Effect.Value switch
    {
        null => sound.Effect.HasExpression,
        AudioEffectGroup group => group.IsEnabled.Value && group.Children.Any(effect => effect.IsEnabled.Value),
        { } effect => effect.IsEnabled.Value,
    });

    // As the last effect, so that it holds back what the others bring above it too.
    public static void AddLimiter(Sound sound, float thresholdDb)
    {
        var limiter = new LimiterEffect { Threshold = { Value = thresholdDb } };
        if (sound.Effect.Value is AudioEffectGroup { IsEnabled.Value: true } group)
        {
            group.Children.Add(limiter);
            return;
        }

        var effects = new AudioEffectGroup();
        if (sound.Effect.Value is { } other)
        {
            sound.Effect.Value = null;
            effects.Children.Add(other);
        }

        effects.Children.Add(limiter);
        sound.Effect.Value = effects;
    }

    private static bool HasKeyFrames(Sound sound)
        => sound.Gain.GetKeyFrameAnimation() is IKeyFrameAnimation animation && sound.Gain.Expression == animation;

    // To three digits, as one sets it by hand. What that changes, 0.04 dB at most, is not heard.
    private static float Round(double percent)
    {
        if (!(percent > 0)) return 0;

        double unit = Math.Pow(10, Math.Floor(Math.Log10(percent)) - 2);
        return (float)(Math.Round(percent / unit) * unit);
    }
}
