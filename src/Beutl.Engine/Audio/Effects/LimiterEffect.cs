using System.ComponentModel.DataAnnotations;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Engine;
using Beutl.Language;
using static Beutl.Audio.Effects.LimiterParameters;

namespace Beutl.Audio.Effects;

/// <summary>
/// Brick-wall peak limiter effect with lookahead. Prevents the output peak
/// amplitude from exceeding <see cref="Threshold"/> using instant attack and
/// exponential (one-pole IIR) release.
/// </summary>
/// <remarks>
/// A <see cref="Lookahead"/> above 0 ms delays the whole signal and its tail is recovered at the clip end.
/// A <see cref="SoundGroup"/> aligns inputs using their fixed latencies. Animated lookahead retains its
/// per-sample delay and uses the existing tail recovery when mixed.
/// The master limiter in <see cref="Beutl.Audio.Composing.Composer"/> limits the mixed bus again afterwards.
/// </remarks>
[Display(Name = nameof(AudioStrings.LimiterEffect), ResourceType = typeof(AudioStrings))]
public sealed partial class LimiterEffect : AudioEffect
{
    public LimiterEffect()
    {
        ScanProperties<LimiterEffect>();
    }

    /// <summary>
    /// Output ceiling in decibels. The peak detector evaluates the maximum
    /// absolute sample value within the lookahead window; whenever it exceeds
    /// this threshold the gain is reduced so the delayed output stays at or
    /// below this ceiling.
    /// </summary>
    [Range(MinThresholdDb, MaxThresholdDb)]
    [Display(
        Name = nameof(AudioStrings.LimiterEffect_Threshold),
        Description = nameof(AudioStrings.LimiterEffect_Threshold_Description),
        ResourceType = typeof(AudioStrings)
    )]
    [SuppressResourceClassGeneration]
    [NumberStep(10, 1)]
    public IExpressionProperty<float> Threshold { get; } = Property.CreateAnimatable(DefaultThresholdDb);

    /// <summary>
    /// Time constant of the gain recovery (one-pole IIR) in milliseconds.
    /// </summary>
    [Range(MinReleaseMs, MaxReleaseMs)]
    [Display(
        Name = nameof(AudioStrings.LimiterEffect_Release),
        Description = nameof(AudioStrings.LimiterEffect_Release_Description),
        ResourceType = typeof(AudioStrings)
    )]
    [SuppressResourceClassGeneration]
    [NumberStep(100, 10)]
    public IExpressionProperty<float> Release { get; } = Property.CreateAnimatable(DefaultReleaseMs);

    /// <summary>
    /// Lookahead window in milliseconds. The output is delayed by this amount
    /// so that gain reduction can begin before a peak arrives. See the type-level
    /// remarks for the latency trade-off and the distinction between natural clip
    /// ends and discontinuities.
    /// </summary>
    [Range(MinLookaheadMs, MaxLookaheadMs)]
    [Display(
        Name = nameof(AudioStrings.LimiterEffect_Lookahead),
        Description = nameof(AudioStrings.LimiterEffect_Lookahead_Description),
        ResourceType = typeof(AudioStrings)
    )]
    [SuppressResourceClassGeneration]
    [NumberStep(5, 0.5)]
    public IExpressionProperty<float> Lookahead { get; } = Property.CreateAnimatable(DefaultLookaheadMs);

    /// <summary>
    /// Gain applied to the output after the limiter stage, in decibels. The
    /// final peak can therefore reach <c>Threshold + MakeupGain</c> dB.
    /// </summary>
    [Range(MinMakeupGainDb, MaxMakeupGainDb)]
    [Display(
        Name = nameof(AudioStrings.LimiterEffect_MakeupGain),
        Description = nameof(AudioStrings.LimiterEffect_MakeupGain_Description),
        ResourceType = typeof(AudioStrings)
    )]
    [SuppressResourceClassGeneration]
    [NumberStep(1, 0.1)]
    public IExpressionProperty<float> MakeupGain { get; } = Property.CreateAnimatable(DefaultMakeupGainDb);

    public override AudioNode CreateNode(AudioContext context, AudioNode inputNode)
    {
        var limiterNode = context.AddNode(
            new LimiterNode
            {
                Threshold = Threshold,
                Release = Release,
                Lookahead = Lookahead,
                MakeupGain = MakeupGain,
            }
        );

        context.Connect(inputNode, limiterNode);
        return limiterNode;
    }

    public override int GetLatencySamples(int sampleRate, int inputLatency = 0)
    {
        base.GetLatencySamples(sampleRate, inputLatency);
        if (!IsEnabled.Value)
            return inputLatency;

        return AudioLatency.SaturatingAdd(inputLatency, LimiterParameters.GetLatencySamples(Lookahead, sampleRate));
    }
}
