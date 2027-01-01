using System.ComponentModel.DataAnnotations;
using Beutl.Audio.Graph;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Audio.Effects;

[Display(Name = nameof(AudioStrings.AudioEffectGroup), ResourceType = typeof(AudioStrings))]
public sealed partial class AudioEffectGroup : AudioEffect
{
    public AudioEffectGroup()
    {
        ScanProperties<AudioEffectGroup>();
    }

    public IListProperty<AudioEffect> Children { get; } = Property.CreateList<AudioEffect>();

    internal override bool ChangesSpeed => Children.Any(item => item.IsEnabled.Value && item.ChangesSpeed);

    internal override double? SpeedFactor
        => Children.Where(item => item.IsEnabled.Value).Aggregate((double?)1, static (factor, item) => factor * item.SpeedFactor);

    public override AudioNode CreateNode(AudioContext context, AudioNode inputNode)
    {
        return Children.Where(item => item.IsEnabled.Value)
            .Aggregate(inputNode, (current, item) => context.CreateEffectNode(item, current));
    }

    // Report the same enabled serial cascade that CreateNode builds.
    public override int GetLatencySamples(int sampleRate, int inputLatency = 0)
    {
        base.GetLatencySamples(sampleRate, inputLatency);
        if (!IsEnabled.Value)
            return inputLatency;

        foreach (AudioEffect item in Children.Where(item => item.IsEnabled.Value))
        {
            int latency = item.GetLatencySamples(sampleRate, inputLatency);
            if (latency < 0)
                throw new InvalidOperationException($"{item.GetType().Name} reported a negative latency ({latency} samples).");

            inputLatency = latency;
        }

        return inputLatency;
    }
}
