using System.ComponentModel.DataAnnotations;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Audio.Effects;

/// <summary>
/// Fades a clip in from silence over <see cref="FadeIn"/> and out to silence over <see cref="FadeOut"/>,
/// shaped by <see cref="Curve"/>.
/// </summary>
/// <remarks>
/// The fades are measured in the clip-local timeline the clip node establishes, so they stay anchored to the clip
/// boundaries across seeks and time mappings. When the two fades together are longer than the clip, they are
/// scaled down proportionally so they meet in the middle instead of overlapping. The effect adds no latency, and
/// a disabled effect (which <see cref="AudioEffectGroup"/> already skips) passes its input through unchanged.
/// </remarks>
[Display(Name = nameof(AudioStrings.FadeEffect), ResourceType = typeof(AudioStrings))]
public sealed partial class FadeEffect : AudioEffect
{
    public FadeEffect()
    {
        ScanProperties<FadeEffect>();
    }

    /// <summary>Length of the fade-in at the start of the clip. Zero disables the fade-in.</summary>
    [Range(typeof(TimeSpan), "00:00:00", "10675199.02:48:05.4775807", ParseLimitsInInvariantCulture = true)]
    [Display(
        Name = nameof(AudioStrings.FadeEffect_FadeIn),
        Description = nameof(AudioStrings.FadeEffect_FadeIn_Description),
        ResourceType = typeof(AudioStrings)
    )]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<MediaTime> FadeIn { get; } = Property.CreateExpression(MediaTime.Zero);

    /// <summary>Length of the fade-out at the end of the clip. Zero disables the fade-out.</summary>
    [Range(typeof(TimeSpan), "00:00:00", "10675199.02:48:05.4775807", ParseLimitsInInvariantCulture = true)]
    [Display(
        Name = nameof(AudioStrings.FadeEffect_FadeOut),
        Description = nameof(AudioStrings.FadeEffect_FadeOut_Description),
        ResourceType = typeof(AudioStrings)
    )]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<MediaTime> FadeOut { get; } = Property.CreateExpression(MediaTime.Zero);

    /// <summary>Shape of the gain envelope both fades follow.</summary>
    [Display(
        Name = nameof(AudioStrings.FadeEffect_Curve),
        Description = nameof(AudioStrings.FadeEffect_Curve_Description),
        ResourceType = typeof(AudioStrings)
    )]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<FadeCurve> Curve { get; } = Property.CreateExpression(FadeCurve.Linear);

    public override AudioNode CreateNode(AudioContext context, AudioNode inputNode)
    {
        if (!IsEnabled.Value)
            return inputNode;

        // The clip node normally supplies the end of the clip through the process context; the effect's own
        // range (inherited from its sound) is only the fallback for graphs built without one.
        var node = context.AddNode(
            new FadeNode
            {
                FadeIn = FadeIn,
                FadeOut = FadeOut,
                Curve = Curve,
                ClipDuration = TimeRange.Value.Duration,
            }
        );
        context.Connect(inputNode, node);
        return node;
    }

    // A fade only multiplies samples; it holds nothing back, so it reports no latency of its own.
    public override int GetLatencySamples(int sampleRate, int inputLatency = 0)
    {
        base.GetLatencySamples(sampleRate, inputLatency);
        return inputLatency;
    }
}
