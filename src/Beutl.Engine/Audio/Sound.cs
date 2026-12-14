using System.ComponentModel.DataAnnotations;
using Beutl.Animation;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Serialization;

namespace Beutl.Audio;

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
        MovePropertyAfter(Pan, Effect);
        MovePropertyAfter(SurroundPan, Pan);
        MovePropertyAfter(CenterLevel, SurroundPan);
        MovePropertyAfter(LfeLevel, CenterLevel);
        MovePropertyAfter(FadeIn, Speed);
        MovePropertyAfter(FadeOut, FadeIn);
        MovePropertyAfter(FadeCurve, FadeOut);
        Effect.Value = new AudioEffectGroup();
    }

    public override CompositionTarget GetCompositionTarget() => CompositionTarget.Audio;

    // Groups and scenes feed the panner in the project layout.
    public virtual AudioChannelLayout GetClipLayout(AudioChannelLayout projectLayout, MediaTime time, DecoderRegistry decoders) => projectLayout;

    /// <summary>Whether <see cref="GetClipLayout"/> can answer differently at another time.</summary>
    public virtual bool HasTimeDependentClipLayout => false;

    [Display(Name = nameof(AudioStrings.Sound_OffsetPosition), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<MediaTime> OffsetPosition { get; } = Property.CreateExpression<MediaTime>();

    [Range(0, float.MaxValue)]
    [Display(Name = nameof(AudioStrings.Sound_Gain), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<float> Gain { get; } = Property.CreateAnimatable(100f);

    [Range(-100, 100)]
    [Display(Name = nameof(AudioStrings.Sound_Pan), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<float> Pan { get; } = Property.CreateAnimatable(0f);

    [Range(0, 100)]
    [Display(Name = nameof(AudioStrings.Sound_SurroundPan), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<float> SurroundPan { get; } = Property.CreateAnimatable(0f);

    [Range(0, 100)]
    [Display(Name = nameof(AudioStrings.Sound_CenterLevel), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<float> CenterLevel { get; } = Property.CreateAnimatable(0f);

    [Range(0, 100)]
    [Display(Name = nameof(AudioStrings.Sound_LfeLevel), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<float> LfeLevel { get; } = Property.CreateAnimatable(0f);

    [Range(0, float.MaxValue)]
    [Display(Name = nameof(AudioStrings.Sound_Speed), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<float> Speed { get; } = Property.CreateAnimatable(100f);

    /// <summary>
    /// Duration of the fade-in applied from silence at this sound's first sample.
    /// Must be non-negative (negative values are treated as zero); zero disables the fade-in.
    /// When <see cref="FadeIn"/> + <see cref="FadeOut"/> exceeds this sound's duration, both
    /// are scaled down proportionally to fit.
    /// </summary>
    [Display(Name = nameof(AudioStrings.Sound_FadeIn), Description = nameof(AudioStrings.Sound_FadeIn_Description), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<MediaTime> FadeIn { get; } = Property.CreateExpression(MediaTime.Zero);

    /// <summary>
    /// Duration of the fade-out applied to silence at this sound's last sample.
    /// Must be non-negative (negative values are treated as zero); zero disables the fade-out.
    /// When <see cref="FadeIn"/> + <see cref="FadeOut"/> exceeds this sound's duration, both
    /// are scaled down proportionally to fit.
    /// </summary>
    [Display(Name = nameof(AudioStrings.Sound_FadeOut), Description = nameof(AudioStrings.Sound_FadeOut_Description), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<MediaTime> FadeOut { get; } = Property.CreateExpression(MediaTime.Zero);

    /// <summary>The envelope shape shared by <see cref="FadeIn"/> and <see cref="FadeOut"/>.</summary>
    [Display(Name = nameof(AudioStrings.Sound_FadeCurve), Description = nameof(AudioStrings.Sound_FadeCurve_Description), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<Beutl.Audio.FadeCurve> FadeCurve { get; } = Property.CreateExpression(Beutl.Audio.FadeCurve.EqualPower);

    [Display(Name = nameof(AudioStrings.AudioEffect), ResourceType = typeof(AudioStrings))]
    public IExpressionProperty<AudioEffect?> Effect { get; } = Property.CreateExpression<AudioEffect?>();

    // Whether a FadeNode belongs in the graph at all. Zero (or negative) fades compose no node,
    // so sounds that never asked for a fade render bit-identically to before.
    private bool HasFade =>
        FadeIn.Value > MediaTime.Zero || FadeOut.Value > MediaTime.Zero
        || AnimationSampler.IsAnimated(FadeIn) || AnimationSampler.IsAnimated(FadeOut);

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
            if (HasFade)
            {
                // The fade runs inside the clip node, so it sees clip-local time and its edges
                // stay glued to the clip's first and last samples even when trimmed. Waveform
                // previews bypass the clip node (includeClipNode: false) and keep their unfaded
                // source peaks, exactly as they already bypass clip trimming.
                var fadeNode = context.CreateFadeNode(FadeIn, FadeOut, FadeCurve, TimeRange.Value.Duration);
                context.Connect(currentNode, fadeNode);
                context.Connect(fadeNode, clipNode);
            }
            else
            {
                context.Connect(currentNode, clipNode);
            }

            currentNode = clipNode;
        }

        context.MarkAsOutput(currentNode);
        return currentNode;
    }

    public partial class Resource
    {
        public abstract SoundSource.Resource? GetSoundSource();

        public virtual AudioChannelMap GetChannelMap() => AudioChannelMap.Auto;
    }
}
