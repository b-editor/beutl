using System.Reactive.Subjects;
using System.Runtime.ExceptionServices;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Models;

/// <summary>
/// The frame and sample providers an export passes to <see cref="EncodingController.Encode"/>, built from what the
/// controller writes: a side the output format cannot hold gets an empty provider, so it neither renders nor reaches
/// the encoder.
/// </summary>
internal sealed class ExportMediaProviders : IDisposable
{
    private readonly Subject<MediaTime> _frameProgress = new();
    private readonly Subject<MediaTime> _sampleProgress = new();
    private SceneRenderer? _renderer;
    private FrameProviderImpl? _frameProvider;
    private SceneComposer? _composer;
    private SampleProviderImpl? _sampleProvider;
    private MixLimiter? _limiter;

    private ExportMediaProviders()
    {
    }

    public IFrameProvider FrameProvider => (IFrameProvider?)_frameProvider ?? DisabledMediaProvider.Instance;

    public ISampleProvider SampleProvider => (ISampleProvider?)_sampleProvider ?? DisabledMediaProvider.Instance;

    /// <summary>Signals the time of each frame as the encoder reads it; silent when video is disabled.</summary>
    public IObservable<MediaTime> FrameProgress => _frameProgress;

    /// <summary>Signals the time of each block of samples as the encoder reads it; silent when audio is disabled.</summary>
    public IObservable<MediaTime> SampleProgress => _sampleProgress;

    /// <summary>The loudness that the export has given the sound, once all of it was read.</summary>
    public double? Loudness => _limiter?.Loudness;

    internal static ExportMediaProviders Create(
        Scene scene,
        FontManager fonts,
        bool videoEnabled,
        bool audioEnabled,
        float renderScale,
        Rational frameRate,
        int sampleRate,
        AudioChannelLayout channelLayout,
        DecoderRegistry decoders,
        Action<Scene>? onFrameRendered,
        BitmapColorSpace? sdrOutputColorSpace,
        LoudnessPlan? loudness = null)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var providers = new ExportMediaProviders();
        try
        {
            if (videoEnabled)
            {
                providers._renderer = ExportRendererFactory.Create(scene, fonts, decoders, renderScale);
                providers._frameProvider = new FrameProviderImpl(
                    scene,
                    frameRate,
                    providers._renderer,
                    providers._frameProgress,
                    onFrameRendered: onFrameRendered,
                    sdrOutputColorSpace: sdrOutputColorSpace);
            }

            if (audioEnabled)
            {
                if (loudness is { } plan) providers._limiter = new MixLimiter(sampleRate, channelLayout, plan);
                providers._composer = providers._limiter is null
                    ? ExportRendererFactory.CreateComposer(scene, fonts, decoders, sampleRate)
                    : ExportRendererFactory.CreateMixComposer(scene, fonts, decoders, sampleRate);
                providers._sampleProvider = new SampleProviderImpl(
                    scene, providers._composer, sampleRate, providers._sampleProgress, channelLayout, ExportRange.From(scene), providers._limiter);
            }

            return providers;
        }
        catch
        {
            providers.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        // The providers read from the renderer and the composer on their own tasks, so they stop first.
        DisposeInOrder(
            () => Release(ref _sampleProvider),
            () => Release(ref _composer),
            () => Release(ref _frameProvider),
            () => Release(ref _renderer),
            _sampleProgress.Dispose,
            _frameProgress.Dispose);
    }

    // Each step runs even when an earlier one throws, as nested finally blocks would, and the last exception is thrown.
    private static void DisposeInOrder(params ReadOnlySpan<Action> steps)
    {
        ExceptionDispatchInfo? last = null;
        foreach (Action step in steps)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                last = ExceptionDispatchInfo.Capture(ex);
            }
        }

        last?.Throw();
    }

    private static void Release<T>(ref T? disposable)
        where T : class, IDisposable
    {
        disposable?.Dispose();
        disposable = null;
    }

    private sealed class DisabledMediaProvider : IFrameProvider, ISampleProvider
    {
        public static DisabledMediaProvider Instance { get; } = new();

        public long FrameCount => 0;

        public Rational FrameRate => new(0, 1);

        public long SampleCount => 0;

        public long SampleRate => 0;

        public ValueTask<Bitmap?> ReadNextFrame() => ValueTask.FromResult<Bitmap?>(null);

        public ValueTask<AudioBuffer?> ReadNextSamples(int length) => ValueTask.FromResult<AudioBuffer?>(null);

        public void Dispose()
        {
        }
    }
}
