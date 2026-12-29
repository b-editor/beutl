using System.Diagnostics;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.IO;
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

    /// <summary>Called with the rendered scene after each frame; see <see cref="ExportMediaProviders"/>.</summary>
    public Action<Scene>? OnFrameRendered { get; init; }

    /// <summary>
    /// Sets up the controller before anything renders: its settings, and any check that should fail the export up
    /// front. <see cref="EncodingController.IsVideoEnabled"/> and <see cref="EncodingController.IsAudioEnabled"/> are
    /// read after it returns.
    /// </summary>
    public Func<EncodingController, CancellationToken, ValueTask>? PrepareAsync { get; init; }

    /// <summary>How long the mattes of removed backgrounds took, also where the export fails after them.</summary>
    public TimeSpan PreparationTime { get; private set; }

    /// <summary>Told how far the subjects of the pictures whose backgrounds are removed are, before anything renders.</summary>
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

        using var output = new StagedOutputFile(destinationPath) { KeepsUnpublishedOutput = true };
        EncodingController controller = encoder.CreateController(output.TemporaryPath);
        if (PrepareAsync is not null)
        {
            await PrepareAsync(controller, cancellationToken).ConfigureAwait(false);
        }

        // Write only what the format holds: an audio-only file (.mp3, .wav) renders no frames.
        bool videoEnabled = controller.IsVideoEnabled;
        bool audioEnabled = controller.IsAudioEnabled;
        // What keeps the mattes counted as wanted while the export draws.
        IDisposable? mattes = null;
        if (videoEnabled)
        {
            // The pages of HTML clips are not left empty for want of their browser: the export waits for it here, off the render thread,
            // and not on the first frame, which would hold up the preview that draws there.
            await HtmlOutputPreparation.PrepareAsync(
                Scene, ExportRange.From(Scene), FrameRate, decoders, cancellationToken).ConfigureAwait(false);
            // The mattes of removed backgrounds are made here too, off the render thread, with a progress of their own.
            long start = Stopwatch.GetTimestamp();
            mattes = await BackgroundRemovalPreparation.PrepareAsync(
                Scene, ExportRange.From(Scene), FrameRate, new SceneRenderServices(fonts, decoders), PreparationProgress, cancellationToken)
                .ConfigureAwait(false);
            if (mattes != null)
                PreparationTime = Stopwatch.GetElapsedTime(start);
        }

        using IDisposable? wanted = mattes;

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
            controller.PreferredSdrFrameColorSpace);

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
    /// <summary>How long it was before anything rendered that the mattes of removed backgrounds took.</summary>
    public TimeSpan PreparationTime { get; init; }
}
