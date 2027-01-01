using System.ComponentModel.DataAnnotations;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Audio.VoiceIsolation;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Serialization;

using static Beutl.Audio.Effects.NoiseReductionParameters;

namespace Beutl.Audio.Effects;

/// <summary>
/// Reduces the noise around voices, or steady background noise such as hiss, hum, fans, and room tone while keeping
/// every other sound.
/// </summary>
/// <remarks>
/// With <see cref="NoiseReductionKeep.VoiceOnly"/> a model that the host downloads isolates the voices. Until it is there, and where the
/// host has none, the sound stays as it is. With <see cref="NoiseReductionKeep.OtherSounds"/> the noise floor is learned continuously
/// from the audio itself, so no noise sample is needed. Sounds that sustain longer than <see cref="Adaptation"/> are
/// indistinguishable from steady noise and are reduced as well. The effect adds no latency: it reads its input ahead of the output.
/// </remarks>
[Display(Name = nameof(AudioStrings.NoiseReductionEffect), ResourceType = typeof(AudioStrings))]
public sealed partial class NoiseReductionEffect : AudioEffect
{
    public NoiseReductionEffect()
    {
        ScanProperties<NoiseReductionEffect>();
    }

    /// <summary>Which sounds stay.</summary>
    [Display(Name = nameof(AudioStrings.NoiseReductionEffect_Keep), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IProperty<NoiseReductionKeep> Keep { get; } = Property.CreateValue(CanIsolateVoices ? NoiseReductionKeep.VoiceOnly : NoiseReductionKeep.OtherSounds);

    /// <summary>
    /// The deepest attenuation applied to what is no voice, in decibels, with <see cref="NoiseReductionKeep.VoiceOnly"/>. 0 dB leaves the
    /// sound as it is.
    /// </summary>
    [Range(MinReductionDb, MaxReductionDb)]
    [Display(Name = nameof(AudioStrings.NoiseReductionEffect_Reduction), Description = nameof(AudioStrings.NoiseReductionEffect_VoiceReduction_Description), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [NumberStep(1, 0.1)]
    public IExpressionProperty<float> VoiceReduction { get; } = Property.CreateAnimatable(DefaultVoiceReductionDb);

    /// <summary>
    /// The deepest attenuation applied to noise, in decibels, with <see cref="NoiseReductionKeep.OtherSounds"/>, as the properties below it.
    /// 0 dB disables the effect.
    /// </summary>
    [Range(MinReductionDb, MaxReductionDb)]
    [Display(Name = nameof(AudioStrings.NoiseReductionEffect_Reduction), Description = nameof(AudioStrings.NoiseReductionEffect_Reduction_Description), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [NumberStep(1, 0.1)]
    public IExpressionProperty<float> Reduction { get; } = Property.CreateAnimatable(DefaultReductionDb);

    /// <summary>How far the estimated noise floor is raised before audio is compared with it, in decibels.</summary>
    [Range(MinSensitivityDb, MaxSensitivityDb)]
    [Display(Name = nameof(AudioStrings.NoiseReductionEffect_Sensitivity), Description = nameof(AudioStrings.NoiseReductionEffect_Sensitivity_Description), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [NumberStep(1, 0.1)]
    public IExpressionProperty<float> Sensitivity { get; } = Property.CreateAnimatable(DefaultSensitivityDb);

    /// <summary>How smoothly the reduction follows the audio over time, in percent.</summary>
    [Range(MinSmoothing, MaxSmoothing)]
    [Display(Name = nameof(AudioStrings.NoiseReductionEffect_Smoothing), Description = nameof(AudioStrings.NoiseReductionEffect_Smoothing_Description), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [NumberStep(10, 1)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Smoothing { get; } = Property.CreateAnimatable(DefaultSmoothing);

    /// <summary>How much past audio the noise floor is learned from, in seconds.</summary>
    [Range(MinAdaptationSeconds, MaxAdaptationSeconds)]
    [Display(Name = nameof(AudioStrings.NoiseReductionEffect_Adaptation), Description = nameof(AudioStrings.NoiseReductionEffect_Adaptation_Description), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [NumberStep(1, 0.1)]
    [Unit(PropertyUnit.Seconds)]
    [DisplayFormat(DataFormatString = "0.00##")]
    public IExpressionProperty<float> Adaptation { get; } = Property.CreateAnimatable(DefaultAdaptationSeconds);

    // ONNX Runtime, which runs the model, is published for every system of Beutl but this one.
    private static bool CanIsolateVoices => !OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.X64;

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);

        // An effect that was saved before there was a choice kept the other sounds. It has the controls of that, and a document that has
        // none of them, such as one that an agent writes, is no such effect.
        if (!context.Contains(nameof(Keep)) && HasControlsOfOtherSounds(context))
            Keep.Value = NoiseReductionKeep.OtherSounds;
    }

    private static bool HasControlsOfOtherSounds(ICoreSerializationContext context)
    {
        string[] names = [nameof(Reduction), nameof(Sensitivity), nameof(Smoothing), nameof(Adaptation)];
        return names.Any(context.Contains)
            || (context is IJsonSerializationContext json
                && new[] { "Animations", "Expressions" }.Any(member => json.GetNode(member) is JsonObject entries && names.Any(entries.ContainsKey)));
    }

    public override AudioNode CreateNode(AudioContext context, AudioNode inputNode)
    {
        IVoiceIsolationProvider? voices = null;
        int sampleRate = context.ChainSampleRate;
        if (Keep.Value == NoiseReductionKeep.VoiceOnly)
        {
            voices = context.Decoders?.VoiceIsolation;
            if (voices is not { IsAvailable: true })
                return inputNode;

            inputNode = Convert(context, inputNode, sampleRate, IVoiceIsolator.SampleRate);
        }

        // Reuse the node across graph updates to keep its position in the stream. Reused upstream
        // nodes may produce different audio after the update, so the node refetches what it has read
        // ahead and relearns the noise floor from it.
        var node = context.CreateNode(
            (Effect: this, Voices: voices),
            static key => new NoiseReductionNode
            {
                Voices = key.Voices,
                VoiceReduction = key.Voices is null ? null : key.Effect.VoiceReduction,
                Reduction = key.Effect.Reduction,
                Sensitivity = key.Effect.Sensitivity,
                Smoothing = key.Effect.Smoothing,
                Adaptation = key.Effect.Adaptation
            },
            static (_, existing) => existing.InvalidateInput(),
            static (key, existing) => ReferenceEquals(existing.Reduction, key.Effect.Reduction) && ReferenceEquals(existing.Voices, key.Voices));
        node.ChannelCount = context.ChannelCount;
        context.Connect(inputNode, node);
        return voices is null ? node : Convert(context, node, IVoiceIsolator.SampleRate, sampleRate);
    }

    // A converter gives the rate that it is asked for, and has to be told the one that it is given.
    private static AudioNode Convert(AudioContext context, AudioNode input, int from, int to)
    {
        if (from == to)
            return input;

        ResampleNode converter = context.CreateResampleNode(from);
        context.Connect(input, converter);
        return converter;
    }
}
