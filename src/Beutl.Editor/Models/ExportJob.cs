using System.Diagnostics;
using System.Globalization;
using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.IO;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;

namespace Beutl.Models;

/// <summary>
/// One export of a scene with one encoder, without any UI: stages the output beside the destination, lets the caller
/// set up the controller, builds the providers from what the controller writes, encodes, and publishes the result.
/// The caller keeps what differs between exports, such as how settings are chosen, how progress is shown and which
/// encoder to fall back to.
/// </summary>
internal sealed class ExportJob(Scene scene, FontManager fonts, DecoderRegistry decoders)
{
    public Scene Scene { get; } = scene ?? throw new ArgumentNullException(nameof(scene));

    public required Rational FrameRate { get; init; }

    public required int SampleRate { get; init; }

    public float RenderScale { get; init; } = 1f;

    /// <summary>How the scene's frames fill an output of another aspect ratio.</summary>
    public FrameFitMode FrameFit { get; init; }

    /// <summary>How loud the sound is to be, or null for as it is mixed.</summary>
    public LoudnessTarget? Loudness { get; init; }

    /// <summary>How loud the mix is, which an export with a <see cref="Loudness"/> measures first unless it is given.</summary>
    public MixLoudness? MixLoudness { get; set; }

    /// <summary>Told how much of the mix is measured, from 0 to 1.</summary>
    public IProgress<double>? LoudnessProgress { get; init; }

    /// <summary>Fails the export in place of replacing a file, when nobody allowed that. An encoder can write more than one.</summary>
    public bool KeepsExistingFiles { get; init; }

    /// <summary>Called with the rendered scene after each frame; see <see cref="ExportMediaProviders"/>.</summary>
    public Action<Scene>? OnFrameRendered { get; init; }

    /// <summary>
    /// Sets up the controller before anything renders: its settings, and any check that should fail the export up
    /// front. <see cref="EncodingController.IsVideoEnabled"/> and <see cref="EncodingController.IsAudioEnabled"/> are
    /// read after it returns.
    /// </summary>
    public Func<EncodingController, CancellationToken, ValueTask>? PrepareAsync { get; init; }

    /// <summary>
    /// How long measuring the mix, the mattes of removed backgrounds, the motion of slow videos and waiting for the model that isolates voices
    /// took, also where the export fails after them.
    /// </summary>
    public TimeSpan PreparationTime { get; private set; }

    /// <summary>
    /// Told how far the analyses of removed backgrounds and of slow videos are, and the download of the model that isolates voices, before
    /// anything renders.
    /// </summary>
    public IProgress<BackgroundMattePreparationProgress>? PreparationProgress { get; init; }

    /// <summary>Starts watching progress while the encoder runs; the result is disposed once encoding ends.</summary>
    public Func<ExportMediaProviders, EncodingController, IDisposable>? ObserveProgress { get; init; }

    /// <summary>Called after encoding with the staged file, before it is published.</summary>
    public Action<EncodingController, string>? AfterEncode { get; init; }

    public async Task<ExportJobResult> RunAsync(
        ControllableEncodingExtension encoder,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        // An update, a reload or the removal of its package waits until the export has ended.
        if (!ExtensionProvider.TryHold(encoder, out IDisposable? hold))
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Strings.Output_EncoderMissing, Path.GetFileName(destinationPath)));

        using IDisposable? held = hold;
        using var output = new StagedOutputFile(destinationPath) { KeepsUnpublishedOutput = true, KeepsExistingFiles = KeepsExistingFiles };
        EncodingController controller = encoder.CreateController(output.TemporaryPath);
        if (PrepareAsync is not null)
        {
            await PrepareAsync(controller, cancellationToken).ConfigureAwait(false);
        }

        // Write only what the format holds: an audio-only file (.mp3, .wav) renders no frames.
        bool videoEnabled = controller.IsVideoEnabled;
        bool audioEnabled = controller.IsAudioEnabled;
        if (audioEnabled)
        {
            // The noise around voices is not left in for want of the model that isolates them.
            long start = Stopwatch.GetTimestamp();
            if (await VoiceIsolationPreparation.PrepareAsync(Scene, ExportRange.From(Scene), decoders, PreparationProgress, cancellationToken)
                .ConfigureAwait(false))
            {
                MixLoudness = null;
                PreparationTime += Stopwatch.GetElapsedTime(start);
            }
        }

        LoudnessPlan? loudness = null;
        if (audioEnabled && Loudness is { } target)
        {
            long start = Stopwatch.GetTimestamp();
            MixLoudness ??= await MixLoudnessAnalyzer.MeasureAsync(
                Scene, fonts, decoders, ExportRange.From(Scene), SampleRate, controller.AudioSettings.GetChannelLayout(), LoudnessProgress, cancellationToken)
                .ConfigureAwait(false);
            PreparationTime += Stopwatch.GetElapsedTime(start);
            loudness = MixLoudness.Plan(target);
        }

        // What keeps the mattes, and the motion of slow videos, counted as wanted while the export draws.
        IDisposable? mattes = null;
        IDisposable? motion = null;
        if (videoEnabled)
        {
            // The pages of HTML clips are not left empty for want of their browser: the export waits for it here, off the render thread,
            // and not on the first frame, which would hold up the preview that draws there.
            await HtmlOutputPreparation.PrepareAsync(
                Scene, ExportRange.From(Scene), FrameRate, decoders, cancellationToken).ConfigureAwait(false);
            // The mattes of removed backgrounds are made here too, off the render thread, with a progress of their own, and so is what the
            // frames between those of slow videos are made with.
            long start = Stopwatch.GetTimestamp();
            var services = new SceneRenderServices(fonts, decoders);
            mattes = await BackgroundRemovalPreparation.PrepareAsync(
                Scene, ExportRange.From(Scene), FrameRate, services, PreparationProgress, cancellationToken).ConfigureAwait(false);
            try
            {
                motion = await FrameInterpolationPreparation.PrepareAsync(
                    Scene, ExportRange.From(Scene), FrameRate, services, PreparationProgress, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                mattes?.Dispose();
                throw;
            }

            if (mattes != null || motion != null)
                PreparationTime += Stopwatch.GetElapsedTime(start);
        }

        using IDisposable? wantedMattes = mattes;
        using IDisposable? wantedMotion = motion;

        using var providers = ExportMediaProviders.Create(
            Scene,
            fonts,
            videoEnabled,
            audioEnabled,
            RenderScale,
            FrameRate,
            SampleRate,
            controller.AudioSettings.GetChannelLayout(),
            decoders,
            OnFrameRendered,
            controller.PreferredSdrFrameColorSpace,
            loudness);

        IFrameProvider frames = providers.FrameProvider;
        if (videoEnabled && FrameFit != FrameFitMode.Letterbox)
        {
            PixelSize size = controller.VideoSettings.DestinationSize.Value;
            controller.VideoSettings.SourceSize.Value = FittedFrameProvider.GetSize(Scene.FrameSize.Value, size, FrameFit);
            frames = new FittedFrameProvider(frames, size, FrameFit);
        }

        using (ObserveProgress?.Invoke(providers, controller))
        {
            await controller.Encode(frames, providers.SampleProvider, cancellationToken)
                .ConfigureAwait(false);
        }

        AfterEncode?.Invoke(controller, output.TemporaryPath);
        IReadOnlyList<string> published = output.Commit(controller.OutputFiles, cancellationToken);
        return new ExportJobResult(
            controller,
            published,
            videoEnabled,
            audioEnabled,
            providers.FrameProvider.FrameCount,
            providers.SampleProvider.SampleCount)
        {
            PreparationTime = PreparationTime,
            Loudness = providers.Loudness,
        };
    }
}

internal sealed record ExportJobResult(
    EncodingController Controller,
    IReadOnlyList<string> PublishedFiles,
    bool VideoEnabled,
    bool AudioEnabled,
    long FrameCount,
    long SampleCount)
{
    /// <summary>How long it was before anything rendered that measuring the mix and the analyses took.</summary>
    public TimeSpan PreparationTime { get; init; }

    /// <summary>The loudness that the sound was given, as it went to the encoder, or null where it was left as it is mixed.</summary>
    public double? Loudness { get; init; }
}
