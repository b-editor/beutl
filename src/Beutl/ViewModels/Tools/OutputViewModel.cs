using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.FFmpegIpc;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.Tools;

public sealed class OutputViewModel : IOutputContext, ISupportOutputPreset, IOutputProgressSource, IOutputDestination, IOutputRunReport
{
    /// <summary>
    /// The key of a preset that sets the output frame size, the frame rate and the sample rate. Platform presets carry
    /// it because their names promise those values; any other preset leaves them as they are.
    /// </summary>
    internal const string AppliesFrameSizeAndRatesKey = "AppliesFrameSizeAndRates";

    // The key of a preset that sets the sample rate, and leaves the frames to the scene.
    internal const string AppliesSampleRateKey = "AppliesSampleRate";

    // The key of a preset that sets the channels, which go by the scene otherwise.
    internal const string AppliesChannelsKey = "AppliesChannels";

    private const string VideoSettingsKey = "VideoSettings";
    private const string AudioSettingsKey = "AudioSettings";

    private readonly EditViewModel _editViewModel;
    internal INotificationService Notifications => _editViewModel.GetRequiredService<INotificationService>();
    private readonly ILogger _logger = Log.CreateLogger<OutputViewModel>();
    private readonly ReadOnlyObservableCollection<ControllableEncodingExtension> _encoders;
    // How often a file that came out above SizeLimit is encoded again, each time at a lower bit rate.
    private const int MaxSizeRetries = 3;
    private readonly CompositeDisposable _disposable = [];
    private readonly OutputProgressTracker _progress = new();
    private (string File, long Bytes)? _written;

    public OutputViewModel(EditViewModel editViewModel)
    {
        _editViewModel = editViewModel;
        Model = editViewModel.Scene;
        Controller = SelectedEncoder
            .CombineLatest(DestinationFile)
            .CombineWithPrevious()
            .Select(obj =>
            {
                var (newEncoder, newFile) = obj.NewValue;
                var (oldEncoder, _) = obj.OldValue;
                if (newEncoder == null || newFile == null) return null;

                EncodingController controller = newEncoder.CreateController(newFile);
                controller.VideoSettings.SourceSize.Value = Model.FrameSize.Value;
                if (oldEncoder == newEncoder
                    && newEncoder.IsSupported(newFile)
                    && Controller?.Value != null)
                {
                    EncoderSettingsJson.CopyTo(Controller.Value.VideoSettings, controller.VideoSettings);
                    EncoderSettingsJson.CopyTo(Controller.Value.AudioSettings, controller.AudioSettings);
                    return controller;
                }

                controller.VideoSettings.FrameRate.Value = Model.GetFrameRate();
                controller.AudioSettings.SampleRate.Value = Model.GetSampleRate();
                controller.AudioSettings.SetChannels(Model.GetChannelLayout().ChannelCount);
                // A new controller starts at the scene's size, whatever default its encoder gives. Settings copied
                // above, because only the destination changed, keep their output size like everything else.
                controller.VideoSettings.DestinationSize.Value = Model.FrameSize.Value;
                return controller;
            })
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposable);

        var videoEnabled = Controller
            .Select(c => c == null || SelectedEncoder.Value?.IsSupported(c.OutputFile) != true
                ? Observable.Return(true)
                : Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                        h => c.VideoSettings.PropertyChanged += h, h => c.VideoSettings.PropertyChanged -= h)
                    .Select(_ => c.IsVideoEnabled)
                    .StartWith(c.IsVideoEnabled))
            .Switch()
            .DistinctUntilChanged();

        // Pre-validate the render surface only when the output uses video.
        SupersampleWarning = SupersampleFactor
            .CombineLatest(Model.FrameSize.GetObservable(), videoEnabled, (factor, frameSize, enabled) =>
            {
                if (!enabled) return null;
                BufferDimensionBudget budget = BufferDimensionBudget.Resolve(BufferBudgetScope.Prediction);
                if (ExportSupersampling.FitsBufferLimit(frameSize, factor, budget)) return null;

                (long width, long height) = ExportSupersampling.GetRenderSize(frameSize, factor);
                return string.Format(
                    MessageStrings.SupersamplingExceedsMaxRenderSize,
                    Math.Max(1, factor), width, height, budget.MaxDimension);
            })
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposable);

        _editViewModel.ExtensionProvider
            .GetExtensions<ControllableEncodingExtension>()
            .AsObservableChangeSet()
            .Filter(DestinationFile.Select<string?, Func<ControllableEncodingExtension, bool>>(f => f == null
                ? _ => false
                : ext => ext.IsSupported(f)))
            .Bind(out _encoders)
            .Subscribe()
            .DisposeWith(_disposable);
    }

    public OutputExtension Extension => SceneOutputExtension.Instance;

    public Scene Model { get; }

    public CoreObject Object => Model;

    public IReactiveProperty<string> Name { get; } = new ReactiveProperty<string>("");

    public ReactivePropertySlim<string?> DestinationFile { get; } = new();

    string? IOutputDestination.DestinationFile => DestinationFile.Value;

    public ReactivePropertySlim<ControllableEncodingExtension?> SelectedEncoder { get; } = new();

    /// <summary>The part of the scene that is exported, or null for all of it.</summary>
    internal ReactivePropertySlim<TimeRange?> Range { get; } = new();

    /// <summary>How the scene's frames fill an output of another aspect ratio.</summary>
    internal ReactivePropertySlim<FrameFitMode> FrameFit { get; } = new();

    /// <summary>What the export panel was set to when it made this output, so that it can open it again.</summary>
    internal JsonObject? PanelState { get; set; }

    /// <summary>How many bytes the file may have, or null for any number. One that has more is encoded again.</summary>
    internal long? SizeLimit { get; set; }

    /// <summary>Export supersampling factor: Off (1) / 2x / 4x.</summary>
    public int[] SupersampleFactors { get; } = [1, 2, 4];

    public ReactivePropertySlim<int> SupersampleFactor { get; } = new(1);

    /// <summary>Warning when the supersampled surface exceeds the buffer limit; null when it fits.</summary>
    public ReadOnlyReactivePropertySlim<string?> SupersampleWarning { get; }

    public ReadOnlyObservableCollection<ControllableEncodingExtension> Encoders => _encoders;

    public ReadOnlyReactivePropertySlim<EncodingController?> Controller { get; }

    IReadOnlyReactiveProperty<OutputProgress> IOutputProgressSource.Progress => _progress.Progress;

    (string File, long Bytes)? IOutputRunReport.Written => _written;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using UsageTelemetry.Operation? usage = UsageTelemetry.Current?.Begin("export");
        try
        {
            await RunCoreAsync(cancellationToken);
            usage?.Complete();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            usage?.Complete("cancelled");
            throw;
        }
    }

    private async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        _written = null;
        _progress.Start();
        cancellationToken.ThrowIfCancellationRequested();

        // Read once: the output can be set to something else during the export, and the export must use what it validated.
        int supersampleFactor = SupersampleFactor.Value;
        string? destinationFile = DestinationFile.Value;
        ControllableEncodingExtension? selectedEncoder = SelectedEncoder.Value;
        EncodingController? settingsController = Controller.Value;
        bool videoEnabled = settingsController?.IsVideoEnabled != false;
        if (videoEnabled)
            EnsureSupersamplingFits();

        // An output that an earlier version saved can lack either.
        if (destinationFile == null)
            throw ReportMissingSetting(Strings.Output_DestinationMissing, nameof(DestinationFile));
        if (selectedEncoder == null)
            throw ReportMissingSetting(Strings.Output_EncoderMissing, nameof(SelectedEncoder));
        if (settingsController == null)
            throw new InvalidOperationException(MessageStrings.UnexpectedError);

        // The export renders this copy, taken on the UI thread, so edits made while it runs do not reach it.
        Scene scene = SceneSnapshot.Create(Model);
        if (Range.Value is { } range)
        {
            scene.Start.Value = range.Start;
            scene.Duration.Value = range.Duration;
        }

        // Collect sources on the UI thread and check File.Exists off-thread; scan the range export renders.
        IReadOnlySet<string> referencedSources =
            ExportSourceValidator.CollectRenderableSources(scene, ExportRange.From(scene),
                videoEnabled, settingsController.IsAudioEnabled, settingsController.VideoSettings.FrameRate.Value);
        IReadOnlyList<string> missingSources = await Task.Run(
            () => ExportSourceValidator.GetMissingPaths(referencedSources),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNoSourceIsMissing(missingSources);

        var settings = new EncodeSettings(
            scene, selectedEncoder, destinationFile,
            settingsController.VideoSettings.FrameRate.Value, settingsController.AudioSettings.SampleRate.Value,
            Math.Max(1, supersampleFactor), FrameFit.Value,
            EncoderSettingsJson.Serialize(settingsController.VideoSettings),
            EncoderSettingsJson.Serialize(settingsController.AudioSettings));
        try
        {
            LogEncodingSettings(settings);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    _written = await EncodeAsync(settings, cancellationToken);
                    break;
                }
                catch (OutputTooLargeException ex) when (attempt < MaxSizeRetries && settings.TryLowerBitRate(ex.Bytes, SizeLimit!.Value))
                {
                    _logger.LogInformation("The file came out at {Bytes} bytes, above the limit of {Limit}. Encoding it again.", ex.Bytes, SizeLimit);
                    _progress.Start();
                }
            }

            _logger.LogInformation("Encoding process completed successfully.");
            ExportNotices.ShowCompleted(Notifications, _written.Value.File);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Encoding cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            ReportEncodingFailure(ex);
            throw;
        }
    }

    // On a worker, publishing included: Cancel has to stay clickable.
    private Task<(string File, long Bytes)> EncodeAsync(EncodeSettings settings, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var job = new ExportJob(
            settings.Scene,
            _editViewModel.GetRequiredService<Beutl.Media.FontManager>(),
            _editViewModel.GetRequiredService<DecoderRegistry>())
        {
            FrameRate = settings.FrameRate,
            SampleRate = settings.SampleRate,
            RenderScale = settings.RenderScale,
            FrameFit = settings.FrameFit,
            PrepareAsync = (controller, _) =>
            {
                if (settings.Video is not null)
                    EncoderSettingsJson.Populate(controller.VideoSettings, settings.Video);
                if (settings.Audio is not null)
                    EncoderSettingsJson.Populate(controller.AudioSettings, settings.Audio);
                controller.VideoSettings.SourceSize.Value = settings.Scene.FrameSize.Value;
                _logger.LogInformation("Using encoding controller: {Controller}", controller);
                if (controller.IsVideoEnabled)
                    ClearEditViewModelCaches();
                return ValueTask.CompletedTask;
            },
            ObserveProgress = (providers, controller) => WatchProgress(settings.Scene, providers, controller, stopwatch),
            AfterEncode = (_, stagedFile) =>
            {
                // Before anything is published, so that a file above the limit never takes the place of an earlier one.
                if (SizeLimit is { } limit && GetFileSize(stagedFile) is var bytes && bytes > limit)
                {
                    string size = $"{limit / 1024d / 1024:0.#} MB";
                    throw new OutputTooLargeException(bytes, string.Format(CultureInfo.CurrentCulture, ExportStrings.Failure_AboveLimit, size));
                }

                // Publishing a long image sequence takes many file operations, so the stage shows while it runs. On the
                // UI thread, as before: a view that stops the run when it sees the stage stops it before anything is
                // published.
                Dispatcher.UIThread.Invoke(_progress.Publish);
            },
        };
        return Task.Run(async () =>
        {
            ExportJobResult done = await job.RunAsync(settings.Encoder, settings.DestinationFile, cancellationToken).ConfigureAwait(false);
            // An encoder that writes several files may not write the file the user named.
            string file = done.PublishedFiles.Count > 0 ? done.PublishedFiles[0] : Path.GetFullPath(settings.DestinationFile);
            return (file, done.PublishedFiles.Sum(GetFileSize));
        });
    }

    // What an encoding is made with. The settings of the encoder are copies, so that a second attempt can change them.
    private sealed record EncodeSettings(
        Scene Scene, ControllableEncodingExtension Encoder, string DestinationFile,
        Rational FrameRate, int SampleRate, float RenderScale, FrameFitMode FrameFit,
        JsonObject? Video, JsonObject? Audio)
    {
        private const int LeastBitRate = 50_000;

        // Takes what was too much off the bit rate of the picture, and a little more. False when it is as low as it gets.
        public bool TryLowerBitRate(long bytes, long limit)
        {
            const string Key = nameof(VideoEncoderSettings.Bitrate);
            if (Video?.TryGetPropertyValueAsJsonValue(Key, out int current) != true || current <= LeastBitRate) return false;

            double seconds = Math.Max(0.1, Scene.Duration.Value.ToSeconds());
            double lower = Math.Min(current * 0.9, current - ((bytes - (limit * 0.97)) * 8 / seconds));
            Video[Key] = (int)Math.Max(LeastBitRate, lower);
            return true;
        }
    }

    private sealed class OutputTooLargeException(long bytes, string message) : Exception(message)
    {
        public long Bytes => bytes;
    }

    private void EnsureSupersamplingFits()
    {
        if (SupersampleWarning.Value is { } supersampleWarning)
        {
            Notifications.ShowError(Strings.Supersampling, supersampleWarning);
            _logger.LogWarning(
                "Encoding blocked: supersampling factor {Factor} exceeds the device buffer limit for frame size {FrameSize}.",
                SupersampleFactor.Value, Model.FrameSize.Value);
            throw CreateReportedFailure(supersampleWarning);
        }
    }

    // Names the output, since the queue can reach one that is not on show.
    private Exception ReportMissingSetting(string format, string setting)
    {
        string message = string.Format(CultureInfo.CurrentCulture, format, Name.Value);
        Notifications.ShowError(ExportStrings.FailedTitle, message);
        _logger.LogWarning("Encoding blocked because the output has no {Setting}.", setting);
        return CreateReportedFailure(message);
    }

    private void EnsureNoSourceIsMissing(IReadOnlyList<string> missingSources)
    {
        if (missingSources.Count > 0)
        {
            string message = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                MessageStrings.ExportMissingSourceFile,
                missingSources[0],
                missingSources.Count);
            Notifications.ShowError(ExportStrings.FailedTitle, message);
            _logger.LogWarning(
                "Encoding blocked because {MissingSourceCount} referenced source file(s) are missing. First missing source: {MissingSource}",
                missingSources.Count,
                missingSources[0]);
            throw CreateReportedFailure(message);
        }
    }

    // Runs on the export's worker once the providers exist; the result is disposed when encoding ends.
    private IDisposable WatchProgress(
        Scene scene,
        ExportMediaProviders providers,
        EncodingController controller,
        Stopwatch stopwatch)
    {
        bool videoEnabled = controller.IsVideoEnabled;
        bool audioEnabled = controller.IsAudioEnabled;
        double whole = ExportRange.From(scene).Duration.ToSeconds() * ((videoEnabled ? 1 : 0) + (audioEnabled ? 1 : 0));
        IObservable<MediaTime> progress = videoEnabled && audioEnabled
            ? providers.FrameProgress.CombineLatest(providers.SampleProgress, (video, audio) => video + audio)
            : videoEnabled ? providers.FrameProgress : providers.SampleProgress;
        return progress.Subscribe(done =>
        {
            if (whole > 0) _progress.Report(Math.Clamp(done.ToSeconds() / whole, 0, 1), stopwatch.Elapsed);
        });
    }

    private void ReportEncodingFailure(Exception ex)
    {
        Notifications.ShowError(
            ExportStrings.FailedTitle, OutputFailureText.Describe(ex) ?? ((IOutputRunReport)this).DescribeFailure(ex) ?? ex.Message);
        OutputFailureReporting.MarkFailureAsReported(ex);
        if (ex is FFmpegWorkerException { FFmpegErrorCode: { } ffmpegErrorCode })
        {
            _logger.LogError(
                ex, "An exception occurred during the encoding process. FFmpegErrorCode={FFmpegErrorCode}",
                ffmpegErrorCode);
        }
        else if (ex is not FFmpegLibrariesNotFoundException)
        {
            _logger.LogError(ex, "An exception occurred during the encoding process.");
        }
    }

    string? IOutputRunReport.DescribeFailure(Exception failure)
        => failure is FFmpegWorkerException worker
            ? FFmpegErrorMessageMapper.TryClassify(worker.FFmpegErrorCode) switch
            {
                FFmpegErrorKind.InvalidData => MessageStrings.FFmpegErrorInvalidData,
                FFmpegErrorKind.DecoderNotFound => MessageStrings.FFmpegErrorDecoderNotFound,
                FFmpegErrorKind.DemuxerNotFound => MessageStrings.FFmpegErrorDemuxerNotFound,
                FFmpegErrorKind.ProtocolNotFound => MessageStrings.FFmpegErrorProtocolNotFound,
                FFmpegErrorKind.StreamNotFound => MessageStrings.FFmpegErrorStreamNotFound,
                _ => null,
            }
            : null;

    private static Exception CreateReportedFailure(string message)
    {
        var failure = new InvalidOperationException(message);
        OutputFailureReporting.MarkFailureAsReported(failure);
        return failure;
    }

    private long GetFileSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read the size of the output file.");
            return 0;
        }
    }

    internal void ClearEditViewModelCaches()
    {
        // Every editor of every window shares one frame cache budget, so clearing it for this export
        // makes room in the background tabs and in the other windows too.
        _editViewModel.EditorService.ClearAllEditorCaches();
        // An export prepares on a worker, and the tabs change on the UI thread.
        EditViewModel[] editors = Dispatcher.UIThread.Invoke(() => _editViewModel.EditorService.TabItems
            .Select(item => item.Context.Value)
            .OfType<EditViewModel>()
            .ToArray());
        foreach (EditViewModel editViewModel in editors)
        {
            try
            {
                editViewModel.Renderer.Value.ClearAllCaches();
            }
            catch (ObjectDisposedException)
            {
                // Its tab was closed in the meantime, and its caches went with it.
            }
        }
    }

    private void LogEncodingSettings(EncodeSettings settings)
    {
        _logger.LogInformation("Encoding settings:");
        _logger.LogInformation("SelectedEncoder: {SelectedEncoder}", settings.Encoder.Name);
        _logger.LogInformation("VideoSettings: {VideoSettings}", settings.Video?.ToJsonString(JsonHelper.SerializerOptions));
        _logger.LogInformation("AudioSettings: {AudioSettings}", settings.Audio?.ToJsonString(JsonHelper.SerializerOptions));
    }

    public void Dispose()
    {
        _logger.LogInformation("Disposing OutputViewModel.");
        _disposable.Dispose();
        _logger.LogInformation("OutputViewModel disposed.");
    }

    private JsonObject? SerializeEncoderSettings(MediaEncoderSettings? settings)
    {
        try
        {
            return EncoderSettingsJson.Serialize(settings);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "An exception occurred during serialization.");
            return null;
        }
    }

    // Settings that cannot be read back are logged and left as they were.
    private void TryPopulate(Action populate)
    {
        try
        {
            populate();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "An exception occurred during deserialization.");
        }
    }

    public void WriteToJson(JsonObject json)
    {
        WriteSettings(json);
        if (Range.Value is { } range)
        {
            json["RangeStart"] = range.Start.Flicks;
            json["RangeDuration"] = range.Duration.Flicks;
        }

        if (PanelState is not null) json[nameof(PanelState)] = PanelState.DeepClone();
        if (SizeLimit is { } limit) json[nameof(SizeLimit)] = limit;

        _logger.LogInformation("State written to JSON.");
    }

    // What a preset holds too.
    private void WriteSettings(JsonObject json)
    {
        json[nameof(Name)] = Name.Value;
        json[nameof(DestinationFile)] = DestinationFile.Value;
        if (SelectedEncoder.Value != null)
        {
            json[nameof(SelectedEncoder)] = TypeFormat.ToString(SelectedEncoder.Value.GetType());
        }

        json[VideoSettingsKey] = SerializeEncoderSettings(Controller.Value?.VideoSettings);
        json[AudioSettingsKey] = SerializeEncoderSettings(Controller.Value?.AudioSettings);

        json[nameof(SupersampleFactor)] = SupersampleFactor.Value;
        if (FrameFit.Value != FrameFitMode.Letterbox) json[nameof(FrameFit)] = FrameFit.Value.ToString();
    }

    public void ReadFromJson(JsonObject json)
    {
        ReadFromJsonCore(json, false);
    }

    private void ReadFromJsonCore(JsonObject json, bool applyingPreset)
    {
        if (DestinationFile.Value == null && applyingPreset)
        {
            string path = Model.Uri!.LocalPath;
            DestinationFile.Value = Path.Combine(
                Path.GetDirectoryName(path)!,
                $"{Path.GetFileNameWithoutExtension(path)}.mp4");
        }

        if (!applyingPreset)
        {
            if (json.TryGetPropertyValueAsJsonValue(nameof(DestinationFile), out string? dstFile))
            {
                DestinationFile.Value = dstFile;
            }

            if (json.TryGetPropertyValueAsJsonValue(nameof(Name), out string? name))
            {
                Name.Value = name;
            }
        }

        if (json.TryGetPropertyValueAsJsonValue(nameof(SelectedEncoder), out string? encoderStr)
            && TypeFormat.ToType(encoderStr) is { } encoderType
            && _editViewModel.ExtensionProvider.GetExtensions<ControllableEncodingExtension>()
                .FirstOrDefault(x => x.GetType() == encoderType) is { } encoder)
        {
            SelectedEncoder.Value = encoder;
        }

        if (json.TryGetPropertyValueAsJsonValue(nameof(SupersampleFactor), out int ssFactor)
            && SupersampleFactors.Contains(ssFactor))
        {
            SupersampleFactor.Value = ssFactor;
        }

        if (!applyingPreset)
        {
            Range.Value = json.TryGetPropertyValueAsJsonValue("RangeStart", out long start)
                          && json.TryGetPropertyValueAsJsonValue("RangeDuration", out long duration)
                ? new TimeRange(new MediaTime(start), new MediaTime(duration))
                : null;
            PanelState = json[nameof(PanelState)]?.DeepClone() as JsonObject;
            SizeLimit = json.TryGetPropertyValueAsJsonValue(nameof(SizeLimit), out long limit) ? limit : null;
        }

        FrameFit.Value = json.TryGetPropertyValueAsJsonValue(nameof(FrameFit), out string? fit) && Enum.TryParse(fit, out FrameFitMode mode)
            ? mode
            : FrameFitMode.Letterbox;

        // A platform preset is named after its frame size and rates, so it says that it applies them. Every other
        // preset, including one saved from an output, leaves them to the scene and the project.
        bool appliesFrameSizeAndRates = applyingPreset
            && json.TryGetPropertyValueAsJsonValue(AppliesFrameSizeAndRatesKey, out bool applies)
            && applies;
        bool appliesSampleRate = appliesFrameSizeAndRates
            || (applyingPreset && json.TryGetPropertyValueAsJsonValue(AppliesSampleRateKey, out bool appliesRate) && appliesRate);

        // Selecting an encoder above also creates the current video/audio settings.
        if (json.TryGetPropertyValue(VideoSettingsKey, out JsonNode? videoNode)
            && videoNode is JsonObject videoObj
            && Controller.Value?.VideoSettings is { } videoSettings)
        {
            if (applyingPreset)
            {
                TryPopulate(() => EncoderSettingsJson.PopulateVideoPreset(
                    videoSettings, videoObj, appliesFrameSizeAndRates));
            }
            else
            {
                TryPopulate(() => EncoderSettingsJson.Populate(videoSettings, videoObj));
            }
        }

        if (json.TryGetPropertyValue(AudioSettingsKey, out JsonNode? audioNode)
            && audioNode is JsonObject audioObj
            && Controller.Value?.AudioSettings is { } audioSettings)
        {
            if (applyingPreset)
            {
                TryPopulate(() =>
                {
                    // The settings of the preset are scaled to the channels that are set.
                    if (json.TryGetPropertyValueAsJsonValue(AppliesChannelsKey, out bool appliesChannels) && appliesChannels
                        && audioObj.TryGetPropertyValueAsJsonValue(nameof(AudioEncoderSettings.Channels), out int channels))
                        audioSettings.Channels.Value = channels;
                    EncoderSettingsJson.PopulateAudioPreset(audioSettings, audioObj, appliesSampleRate);
                });
            }
            else
            {
                TryPopulate(() => EncoderSettingsJson.Populate(audioSettings, audioObj));
            }
        }

        _logger.LogInformation("State read from JSON.");
    }

    public void Apply(JsonObject preset)
    {
        ReadFromJsonCore(preset, true);
    }

    public JsonObject ToPreset()
    {
        var obj = new JsonObject();
        WriteSettings(obj);
        return obj;
    }
}
