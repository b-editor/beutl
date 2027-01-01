using System.ComponentModel.DataAnnotations;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Serialization;

namespace Beutl.Audio;

[Display(Name = nameof(UndisplayableDataStrings.Element), ResourceType = typeof(UndisplayableDataStrings))]
public sealed partial class FallbackSound : Sound, IFallback
{
    public partial class Resource
    {
        // A sound whose type did not load is silent.
        public override SoundSource.Resource? GetSoundSource() => null;
    }
}

[FallbackType(typeof(FallbackSound))]
public abstract partial class Sound : EngineObject
{
    public Sound()
    {
        ScanProperties<Sound>();
        ReorderProperties(Gain, Speed, OffsetPosition);
        MovePropertyAfter(Pan, Effect);
        MovePropertyAfter(SurroundPan, Pan);
        MovePropertyAfter(CenterLevel, SurroundPan);
        MovePropertyAfter(LfeLevel, CenterLevel);
        Effect.Value = new AudioEffectGroup();
    }

    public override CompositionTarget GetCompositionTarget() => CompositionTarget.Audio;

    // Groups and scenes feed the panner in the project layout.
    public virtual AudioChannelLayout GetClipLayout(AudioChannelLayout projectLayout, MediaTime time, DecoderRegistry decoders) => projectLayout;

    /// <summary>Whether <see cref="GetClipLayout"/> can answer differently at another time.</summary>
    public virtual bool HasTimeDependentClipLayout => false;

    [Display(Name = nameof(AudioStrings.Sound_OffsetPosition), ResourceType = typeof(AudioStrings))]
    [SettingKind(SettingKind.Content)]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<MediaTime> OffsetPosition { get; } = Property.CreateExpression<MediaTime>();

    [Range(0, float.MaxValue)]
    [Unit(PropertyUnit.Percent)]
    [Display(Name = nameof(AudioStrings.Sound_Gain), ResourceType = typeof(AudioStrings))]
    [SettingKind(SettingKind.Volume)]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<float> Gain { get; } = Property.CreateAnimatable(100f);

    [Range(-100, 100)]
    [Display(Name = nameof(AudioStrings.Sound_Pan), ResourceType = typeof(AudioStrings))]
    [SettingKind(SettingKind.Volume)]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<float> Pan { get; } = Property.CreateAnimatable(0f);

    [Range(0, 100)]
    [Display(Name = nameof(AudioStrings.Sound_SurroundPan), ResourceType = typeof(AudioStrings))]
    [SettingKind(SettingKind.Volume)]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<float> SurroundPan { get; } = Property.CreateAnimatable(0f);

    [Range(0, 100)]
    [Display(Name = nameof(AudioStrings.Sound_CenterLevel), ResourceType = typeof(AudioStrings))]
    [SettingKind(SettingKind.Volume)]
    [SuppressResourceClassGeneration]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> CenterLevel { get; } = Property.CreateAnimatable(0f);

    [Range(0, 100)]
    [Display(Name = nameof(AudioStrings.Sound_LfeLevel), ResourceType = typeof(AudioStrings))]
    [SettingKind(SettingKind.Volume)]
    [SuppressResourceClassGeneration]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> LfeLevel { get; } = Property.CreateAnimatable(0f);

    [Range(0, float.MaxValue)]
    [Unit(PropertyUnit.Percent)]
    [Display(Name = nameof(AudioStrings.Sound_Speed), ResourceType = typeof(AudioStrings))]
    [SettingKind(SettingKind.Speed)]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<float> Speed { get; } = Property.CreateAnimatable(100f);

    [Display(Name = nameof(AudioStrings.AudioEffect), ResourceType = typeof(AudioStrings),
        GroupName = nameof(AudioStrings.AudioEffect))]
    public IExpressionProperty<AudioEffect?> Effect { get; } = Property.CreateExpression<AudioEffect?>();

    // How much faster its effects play it than Speed says, or null where that changes over time.
    internal double? EffectSpeedFactor => Effect.Value is { IsEnabled.Value: true } effect ? effect.SpeedFactor : 1;

    public virtual void Compose(AudioContext context, Resource resource)
        => ComposeCore(context, resource, previewOffset: null);

    internal AudioNode? ComposeForWaveformPreview(AudioContext context, Resource resource, MediaTime offsetDelta)
        => ComposeCore(context, resource, offsetDelta);

    private AudioNode? ComposeCore(AudioContext context, Resource resource, MediaTime? previewOffset)
    {
        if (!IsEnabled.Value)
        {
            return null;
        }

        var soundSource = resource.GetSoundSource();
        // SampleRate <= 0 marks an unreadable source (e.g. a video-only file, #2183); composing a
        // ResampleNode at zero rate would throw, so emit silence instead.
        if (soundSource == null || soundSource.SampleRate <= 0)
        {
            if (!previewOffset.HasValue)
                AudioReadScope.AddUnavailableSource(context, TimeRange.Value);
            return null;
        }

        var sourceNode = context.CreateSourceNode(soundSource, resource.GetChannelMap());
        var clipLayout = sourceNode.ClipLayout;

        var shiftNode = previewOffset is { } offsetDelta && offsetDelta != MediaTime.Zero
            ? context.CreateShiftNode(OffsetPosition.Value + offsetDelta)
            : context.CreateShiftNode(OffsetPosition);
        context.Connect(sourceNode, shiftNode);

        var speedNode = context.CreateSpeedNode(Speed, clipLayout.ChannelCount);
        context.Connect(shiftNode, speedNode);

        return ComposeOutputStages(context, speedNode, clipLayout, soundSource.SampleRate, includeClipNode: !previewOffset.HasValue);
    }

    // What every kind of sound ends with, after input delivers its audio in inputLayout. Input at a source's own rate
    // keeps it through the effects, so that a ResamplingEffect can convert it the way it is asked to, and whatever is
    // left at the source's rate is converted after them.
    private protected AudioNode ComposeOutputStages(
        AudioContext context, AudioNode input, AudioChannelLayout inputLayout, int? sourceSampleRate = null,
        bool includeClipNode = true)
    {
        context.ChainSampleRate = sourceSampleRate ?? context.SampleRate;
        var pannerNode = context.CreatePannerNode(Pan, SurroundPan, CenterLevel, LfeLevel, inputLayout);
        context.Connect(input, pannerNode);

        var gainNode = context.CreateGainNode(Gain);
        context.Connect(pannerNode, gainNode);

        AudioNode currentNode = gainNode;

        if (Effect.Value is { IsEnabled.Value: true } effect)
        {
            currentNode = context.CreateSoundEffectChain(effect, currentNode);
        }

        if (sourceSampleRate.HasValue)
        {
            // After a ResamplingEffect the audio is at the project's rate already, and this passes it through.
            var resampleNode = context.CreateResampleNode(context.ChainSampleRate);
            context.Connect(currentNode, resampleNode);
            currentNode = resampleNode;
            context.ChainSampleRate = context.SampleRate;
        }

        if (includeClipNode)
        {
            // ClipNodeを作成（EffectがローカルTimeRangeを前提としているため）
            var clipNode = context.CreateClipNode(TimeRange.Value.Start, TimeRange.Value.Duration);
            context.Connect(currentNode, clipNode);
            currentNode = clipNode;
        }

        context.MarkAsOutput(currentNode);
        return currentNode;
    }

    public partial class Resource
    {
        public abstract SoundSource.Resource? GetSoundSource();

        public virtual AudioChannelMap GetChannelMap() => AudioChannelMap.Auto;

        // What the effects need of the host is found there.
        internal DecoderRegistry? Decoders { get; private set; }

        partial void PreReconcile(Sound obj, CompositionContext context) => Decoders = context.Decoders;
    }
}
