using System.ComponentModel.DataAnnotations;
using Beutl.Animation;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Engine;
using Beutl.Language;
using static Beutl.Audio.Effects.TimeStretchParameters;

namespace Beutl.Audio.Effects;

/// <summary>Changes playback speed while preserving the original pitch.</summary>
[Display(Name = nameof(AudioStrings.TimeStretchEffect), ResourceType = typeof(AudioStrings))]
public sealed partial class TimeStretchEffect : AudioEffect
{
    public TimeStretchEffect()
    {
        ScanProperties<TimeStretchEffect>();
    }

    [Range(MinSpeed, MaxSpeed)]
    [Display(Name = nameof(AudioStrings.TimeStretchEffect_Speed),
        Description = nameof(AudioStrings.TimeStretchEffect_Speed_Description), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Speed { get; } = Property.CreateAnimatable(DefaultSpeed);

    internal override bool ChangesSpeed => true;

    internal override double? SpeedFactor => AnimationSampler.IsAnimated(Speed) ? null : Normalize(Speed.Value) / 100d;

    public override AudioNode CreateNode(AudioContext context, AudioNode inputNode)
    {
        var node = context.CreateNode(
            Speed,
            static speed => new TimeStretchNode { Speed = speed },
            static (speed, existing) => existing.Speed = speed,
            static (speed, existing) => ReferenceEquals(existing.Speed, speed));
        node.ChannelCount = context.ChannelCount;
        context.Connect(inputNode, node);
        return node;
    }

    public override int GetLatencySamples(int sampleRate, int inputLatency = 0)
    {
        base.GetLatencySamples(sampleRate, inputLatency);
        if (!IsEnabled.Value || inputLatency == 0 || inputLatency == int.MaxValue)
            return inputLatency;

        double scaled = Math.Ceiling(inputLatency / GetMinimumSpeedFactor(Speed));
        return scaled >= int.MaxValue ? int.MaxValue : (int)scaled;
    }
}
