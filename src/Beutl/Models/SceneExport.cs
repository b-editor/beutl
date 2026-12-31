using System.Text.Json.Nodes;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Encoding;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Models;

// The export of a scene as the export panel sets it up, whether it runs for this computer or for another one. The scene is
// a copy that nobody edits, and the settings of the encoder are what its own classes write. A file that comes out above
// SizeLimit is encoded again, each time at a lower bit rate, before it takes the place of an earlier one.
internal sealed class SceneExport(Scene scene, ControllableEncodingExtension encoder, string destinationFile)
{
    private const int MaxSizeRetries = 3;
    private const int LeastBitRate = 50_000;
    private static readonly ILogger s_logger = Log.CreateLogger<SceneExport>();

    public required Rational FrameRate { get; init; }

    public required int SampleRate { get; init; }

    public float RenderScale { get; init; } = 1;

    public FrameFitMode FrameFit { get; init; }

    public JsonObject? Video { get; init; }

    public JsonObject? Audio { get; init; }

    // How many bytes the file may have, or null for any number.
    public long? SizeLimit { get; init; }

    // How loud the sound is to be, or null for as it is mixed.
    public LoudnessTarget? Loudness { get; init; }

    // What the finished file gets as its chapters, by their times.
    public IReadOnlyList<ExportChapter> Chapters { get; init; } = [];

    // Called on a worker once the settings are in place, and before anything renders.
    public Action<EncodingController>? Prepared { get; init; }

    // Called on a worker once everything is encoded, and before the files are put in place.
    public Action? Publishing { get; init; }

    // How long the last run prepared before it rendered, with every time that it had to encode again, which is no measure of how fast it
    // renders.
    public TimeSpan Preparation { get; private set; }

    // The loudness that the last run gave the sound, or null when it left it alone.
    public double? WrittenLoudness { get; private set; }

    // The chapters that the last run could not put into its file. It has everything else.
    public bool LacksChapters { get; private set; }

    // How loud the mix is, which does not change when the scene is encoded again.
    private MixLoudness? _mixLoudness;

    // The files that it wrote, the first one being the one that was asked for, and the size of all of them.
    public async Task<(IReadOnlyList<string> Files, long Bytes)> RunAsync(
        FontManager fonts, DecoderRegistry decoders, OutputProgressTracker progress, CancellationToken cancellationToken)
    {
        Preparation = TimeSpan.Zero;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await EncodeAsync(fonts, decoders, progress, cancellationToken);
            }
            catch (TooLargeException ex) when (attempt < MaxSizeRetries && TryLowerBitRate(ex.Bytes, SizeLimit!.Value))
            {
                s_logger.LogInformation("The file came out at {Bytes} bytes, above the limit of {Limit}. Encoding it again.", ex.Bytes, SizeLimit);
                progress.Start();
            }
        }
    }

    // On a worker, publishing included: Cancel has to stay clickable.
    private Task<(IReadOnlyList<string> Files, long Bytes)> EncodeAsync(
        FontManager fonts, DecoderRegistry decoders, OutputProgressTracker progress, CancellationToken cancellationToken)
    {
        var job = new ExportJob(scene, fonts, decoders)
        {
            FrameRate = FrameRate,
            SampleRate = SampleRate,
            RenderScale = RenderScale,
            FrameFit = FrameFit,
            Loudness = Loudness,
            MixLoudness = _mixLoudness,
            LoudnessProgress = new MeasuringReports(progress),
            PrepareAsync = (controller, _) =>
            {
                if (Video is not null)
                    EncoderSettingsJson.Populate(controller.VideoSettings, Video);
                if (Audio is not null)
                    EncoderSettingsJson.Populate(controller.AudioSettings, Audio);
                controller.VideoSettings.SourceSize.Value = scene.FrameSize.Value;
                s_logger.LogInformation("Using encoding controller: {Controller}", controller);
                Prepared?.Invoke(controller);
                return ValueTask.CompletedTask;
            },
            PreparationProgress = new PreparationReports(progress),
            ObserveProgress = (providers, controller) =>
            {
                // What is reported of the render starts over, without the time that the preparation took.
                progress.Start();
                return WatchProgress(progress, providers, controller, Stopwatch.StartNew());
            },
            AfterEncode = (_, stagedFile) =>
            {
                LacksChapters = Chapters.Count > 0 && !AddChapters(stagedFile, Chapters, scene, cancellationToken);
                // Before anything is published, so that a file above the limit never takes the place of an earlier one.
                if (SizeLimit is { } limit && GetFileSize(stagedFile) is var bytes && bytes > limit)
                {
                    string size = $"{limit / 1024d / 1024:0.#} MB";
                    throw new TooLargeException(bytes, string.Format(CultureInfo.CurrentCulture, ExportStrings.Failure_AboveLimit, size));
                }

                Publishing?.Invoke();
            },
        };
        return Task.Run(async () =>
        {
            ExportJobResult done;
            try
            {
                done = await job.RunAsync(encoder, destinationFile, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Preparation += job.PreparationTime;
                _mixLoudness = job.MixLoudness;
            }

            WrittenLoudness = done.Loudness;

            // An encoder that writes several files may not write the file that was named.
            IReadOnlyList<string> files = done.PublishedFiles.Count > 0 ? done.PublishedFiles : [Path.GetFullPath(destinationFile)];
            return (files, files.Sum(GetFileSize));
        });
    }

    // False when the file has no place for them, or the disk has none. It has everything else then. Canceling spoils the file.
    internal static bool AddChapters(string file, IReadOnlyList<ExportChapter> chapters, Scene scene, CancellationToken cancellationToken)
        => AddChapters(file, chapters, scene.Uri is { } uri ? Path.GetFileNameWithoutExtension(uri.LocalPath) : scene.Name.Value, cancellationToken);

    // opening names what comes before the first chapter.
    internal static bool AddChapters(string file, IReadOnlyList<ExportChapter> chapters, string opening, CancellationToken cancellationToken = default)
    {
        if (Mp4ChapterWriter.TryWrite(file, chapters, opening, cancellationToken)) return true;

        s_logger.LogWarning("The chapters could not be put into {File}.", file);
        return false;
    }

    // Runs on the export's worker once the providers exist; the result is disposed when encoding ends.
    private IDisposable WatchProgress(
        OutputProgressTracker tracker, ExportMediaProviders providers, EncodingController controller, Stopwatch stopwatch)
    {
        bool videoEnabled = controller.IsVideoEnabled;
        bool audioEnabled = controller.IsAudioEnabled;
        double whole = ExportRange.From(scene).Duration.ToSeconds() * ((videoEnabled ? 1 : 0) + (audioEnabled ? 1 : 0));
        IObservable<MediaTime> progress = videoEnabled && audioEnabled
            ? providers.FrameProgress.CombineLatest(providers.SampleProgress, (video, audio) => video + audio)
            : videoEnabled ? providers.FrameProgress : providers.SampleProgress;
        return progress.Subscribe(done =>
        {
            if (whole > 0) tracker.Report(Math.Clamp(done.ToSeconds() / whole, 0, 1), stopwatch.Elapsed);
        });
    }

    // Takes what was too much off the bit rate of the picture, and a little more. False when it is as low as it gets.
    private bool TryLowerBitRate(long bytes, long limit)
    {
        const string Key = nameof(VideoEncoderSettings.Bitrate);
        if (Video?.TryGetPropertyValueAsJsonValue(Key, out int current) != true || current <= LeastBitRate) return false;

        double seconds = Math.Max(0.1, ExportRange.PartOf(scene).Duration.ToSeconds());
        double lower = Math.Min(current * 0.9, current - ((bytes - (limit * 0.97)) * 8 / seconds));
        Video[Key] = (int)Math.Max(LeastBitRate, lower);
        return true;
    }

    private static long GetFileSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex)
        {
            s_logger.LogDebug(ex, "Failed to read the size of the output file.");
            return 0;
        }
    }

    // Shows the analysis of backgrounds and that of motion as stages of their own, with what they have made of what they have to, and the
    // download of a model, for which either of them waits, as another.
    internal static OutputProgress DescribePreparation(BackgroundMattePreparationProgress value)
        => value is { DownloadSize: > 0 and var size }
            ? new OutputProgress(OutputStage.Downloading, Math.Clamp((double)value.DownloadedBytes / size, 0, 1))
            : new OutputProgress(
                value.IsMotion ? OutputStage.AnalyzingMotion : OutputStage.Analyzing,
                value.WantedFrames > 0 ? (double)value.MadeFrames / value.WantedFrames : 0,
                value.Remaining);

    private sealed class PreparationReports(OutputProgressTracker tracker) : IProgress<BackgroundMattePreparationProgress>
    {
        public void Report(BackgroundMattePreparationProgress value) => tracker.Follow(DescribePreparation(value));
    }

    // It comes with every second of sound, which is many times in the time that a percent takes in a long scene.
    private sealed class MeasuringReports(OutputProgressTracker tracker) : IProgress<double>
    {
        private int _percent = -1;

        public void Report(double value)
        {
            int percent = (int)(value * 100);
            if (percent == _percent) return;

            _percent = percent;
            tracker.Follow(new OutputProgress(OutputStage.Measuring, value));
        }
    }

    private sealed class TooLargeException(long bytes, string message) : Exception(message)
    {
        public long Bytes => bytes;
    }
}
