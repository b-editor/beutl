using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.FFmpegIpc;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.Services.OtherComputers;
using Beutl.Services.PrimitiveImpls;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.Tools;

public sealed class OutputViewModel : IOutputContext, ISupportOutputPreset, IOutputProgressSource, IOutputDestination, IOutputRunReport, IOutputElsewhere
{
    /// <summary>
    /// The key of a preset that sets the output frame size, the frame rate and the sample rate. Platform presets carry
    /// it because their names promise those values; any other preset leaves them as they are.
    /// </summary>
    internal const string AppliesFrameSizeAndRatesKey = ExportPresetFormat.AppliesFrameSizeAndRates;

    // The key of a preset that sets the sample rate, and leaves the frames to the scene.
    internal const string AppliesSampleRateKey = ExportPresetFormat.AppliesSampleRate;

    // The key of a preset that sets the channels, which go by the scene otherwise.
    internal const string AppliesChannelsKey = ExportPresetFormat.AppliesChannels;

    private const string VideoSettingsKey = ExportPresetFormat.Video;
    private const string AudioSettingsKey = ExportPresetFormat.Audio;

    private readonly IExportEditor _editor;
    internal INotificationService Notifications => _editor.GetRequiredService<INotificationService>();
    private readonly ILogger _logger = Log.CreateLogger<OutputViewModel>();
    private readonly ReadOnlyObservableCollection<ControllableEncodingExtension> _encoders;
    private readonly CompositeDisposable _disposable = [];
    private readonly OutputProgressTracker _progress = new();
    private (string File, long Bytes)? _written;
    private TimeSpan _preparation;
    private double? _writtenLoudness;
    private string? _writtenChapters;
    // Of the run on another computer.
    private TaskCompletionSource _sent = new();
    private TaskCompletionSource _left = new();
    private bool _stopsQueue;

    internal OutputViewModel(IExportEditor editor)
    {
        _editor = editor;
        Model = editor.Scene;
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

        editor.GetRequiredService<ExtensionProvider>()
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

    /// <summary>How loud the sound is to be in LUFS, or null for as it is mixed.</summary>
    internal ReactivePropertySlim<double?> Loudness { get; } = new();

    /// <summary>What no peak of a sound with a <see cref="Loudness"/> goes above, in dBTP.</summary>
    internal ReactivePropertySlim<double> PeakLimit { get; } = new(Editor.Services.LoudnessTarget.DefaultPeakLimitDb);

    /// <summary>
    /// What the user chose for markers of the scene that are to be chapters, by the IDs of the markers, or null when the file is to
    /// have no chapters.
    /// </summary>
    internal ReactivePropertySlim<IReadOnlyDictionary<Guid, bool>?> ChapterMarkers { get; } = new();

    internal LoudnessTarget? LoudnessTarget => Loudness.Value is { } lufs ? new LoudnessTarget(lufs, PeakLimit.Value) : null;

    /// <summary>The computer that exports, or null for this one. A scene of another computer is exported there.</summary>
    internal ExportComputer? Computer { get => _editor.Elsewhere?.Computer ?? field; set; }

    string? IOutputElsewhere.ComputerKey => Computer?.Key.Value;

    string? IOutputElsewhere.ComputerName => Computer?.Name;

    private SentExports? SentExports => _editor.GetService<RemoteControlService>()?.SentExports;

    /// <summary>Tells the exports that another computer makes for this output from all others. It is saved with the output.</summary>
    public Guid Id { get; private set; } = Guid.NewGuid();

    bool IOutputElsewhere.WasSent => SentExports?.Find(Id)?.GoesOnElsewhere == true;

    Task IOutputElsewhere.Sent => _sent.Task;

    bool IOutputElsewhere.HasLeft => _left.Task.IsCompleted;

    bool IOutputElsewhere.StopsQueue => _stopsQueue;

    void IOutputElsewhere.Leave() => _left.TrySetResult();

    /// <summary>Export supersampling factor: Off (1) / 2x / 4x.</summary>
    public int[] SupersampleFactors { get; } = [1, 2, 4];

    public ReactivePropertySlim<int> SupersampleFactor { get; } = new(1);

    /// <summary>Warning when the supersampled surface exceeds the buffer limit; null when it fits.</summary>
    public ReadOnlyReactivePropertySlim<string?> SupersampleWarning { get; }

    public ReadOnlyObservableCollection<ControllableEncodingExtension> Encoders => _encoders;

    public ReadOnlyReactivePropertySlim<EncodingController?> Controller { get; }

    IReadOnlyReactiveProperty<OutputProgress> IOutputProgressSource.Progress => _progress.Progress;

    (string File, long Bytes)? IOutputRunReport.Written => _written;

    TimeSpan IOutputRunReport.Preparation => _preparation;

    double? IOutputRunReport.Loudness => _writtenLoudness;

    string? IOutputRunReport.Chapters => _writtenChapters;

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
        _preparation = TimeSpan.Zero;
        _writtenLoudness = null;
        _writtenChapters = null;
        _progress.Start();
        cancellationToken.ThrowIfCancellationRequested();
        if (Computer is { } computer)
        {
            await RunElsewhereAsync(computer, cancellationToken);
            return;
        }

        // Read once: the output can be set to something else during the export, and the export must use what it validated.
        int supersampleFactor = SupersampleFactor.Value;
        string? destinationFile = DestinationFile.Value;
        ControllableEncodingExtension? selectedEncoder = SelectedEncoder.Value;
        EncodingController? settingsController = Controller.Value;
        bool videoEnabled = settingsController?.IsVideoEnabled != false;
        if (videoEnabled)
            EnsureSupersamplingFits();

        EnsureHasSettings(destinationFile, selectedEncoder, settingsController);

        ExportChapter[] chapters = CollectChapters();
        // The export renders this copy, taken on the UI thread, so edits made while it runs do not reach it.
        Scene scene = SceneSnapshot.Create(Model);
        if (Range.Value is { } range)
        {
            scene.Start.Value = range.Start;
            scene.Duration.Value = range.Duration;
        }

        // Collect sources on the UI thread and check File.Exists and that decoders open them off-thread; scan the range export renders.
        IReadOnlyList<ExportSourceValidator.ExportSourceFile> referencedSources =
            ExportSourceValidator.CollectFileSources(scene, ExportRange.From(scene),
                videoEnabled, settingsController.IsAudioEnabled, settingsController.VideoSettings.FrameRate.Value);
        DecoderRegistry decoders = _editor.GetRequiredService<DecoderRegistry>();
        ExportSourceValidator.ExportSourceCheck sourceCheck = await ExportSourceValidator.CheckSourcesAsync(
            referencedSources, decoders, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNoSourceIsMissing(sourceCheck.Missing);
        EnsureNoSourceIsUnopenable(sourceCheck.Unopenable);

        var export = new SceneExport(scene, selectedEncoder, destinationFile)
        {
            FrameRate = settingsController.VideoSettings.FrameRate.Value,
            SampleRate = settingsController.AudioSettings.SampleRate.Value,
            RenderScale = Math.Max(1, supersampleFactor),
            FrameFit = FrameFit.Value,
            Video = EncoderSettingsJson.Serialize(settingsController.VideoSettings),
            Audio = EncoderSettingsJson.Serialize(settingsController.AudioSettings),
            SizeLimit = SizeLimit,
            Loudness = LoudnessTarget,
            Chapters = chapters,
            Prepared = controller =>
            {
                if (controller.IsVideoEnabled) ClearEditViewModelCaches();
            },
            // Publishing a long image sequence takes many file operations, so the stage shows while it runs. On the UI
            // thread, as before: a view that stops the run when it sees the stage stops it before anything is published.
            Publishing = () => Dispatcher.UIThread.Invoke(_progress.Publish),
        };
        try
        {
            LogEncodingSettings(selectedEncoder, export);
            (IReadOnlyList<string> files, long bytes) = await export.RunAsync(
                _editor.GetRequiredService<Beutl.Media.FontManager>(), _editor.GetRequiredService<DecoderRegistry>(),
                _progress, cancellationToken);
            _written = (files[0], bytes);
            _preparation = export.Preparation;
            _writtenLoudness = export.WrittenLoudness;
            ReportChapters(chapters, export.LacksChapters);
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

    // Has the other computer export, or goes on with what it is making already for this output, as after Beutl was started again.
    private async Task RunElsewhereAsync(ExportComputer computer, CancellationToken cancellationToken)
    {
        (_sent, _left, _stopsQueue) = (new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously), false);
        SentExport? export = null;
        try
        {
            SentExports exports = SentExports!;
            export = exports.Find(Id) ?? exports.Start(await CreateRequestAsync(computer, cancellationToken));
            export.HasQueue = true;
            _ = FollowSentAsync(export.Sent, _sent);
            using IDisposable progress = export.Progress.ObserveOnUIDispatcher().Subscribe(_progress.Follow);
            await Task.WhenAny(export.Completion, _left.Task).WaitAsync(cancellationToken);
            // Its editor closes, and the export goes on without it. The next editor hears what comes of it, also when it has just ended.
            if (_left.Task.IsCompleted)
            {
                export.HasQueue = false;
                return;
            }

            try
            {
                _written = await export.Completion;
                _writtenLoudness = export.Loudness;
                _writtenChapters = export.Chapters;
            }
            finally
            {
                exports.TakeResult(Id);
            }
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) export?.Stop();
            // Beutl closes, and the next start goes on with it.
            else if (export is { WasStopped: false }) _left.TrySetResult();
            _stopsQueue = export?.StopsQueue == true;
            throw;
        }
        catch (Exception ex)
        {
            // The user hears of it from the export itself, as it can fail without its editor too.
            if (export is not null) OutputFailureReporting.MarkFailureAsReported(ex);
            throw;
        }
        finally
        {
            _sent.TrySetCanceled(CancellationToken.None);
        }
    }

    private static async Task FollowSentAsync(Task sent, TaskCompletionSource completion)
    {
        await sent.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (sent.IsCompletedSuccessfully) completion.TrySetResult();
    }

    // The scene is copied here, on the UI thread, so edits made from now on do not reach the export.
    private async Task<SentExportRequest> CreateRequestAsync(ExportComputer computer, CancellationToken cancellationToken)
    {
        string? file = DestinationFile.Value;
        ControllableEncodingExtension? encoder = SelectedEncoder.Value;
        EncodingController? controller = Controller.Value;
        EnsureHasSettings(file, encoder, controller);
        var settings = new ComputerExportSettings(
            Path.GetFileName(file), ComputerExportFormats.Describe(encoder, controller),
            EncoderSettingsJson.Serialize(controller.VideoSettings), EncoderSettingsJson.Serialize(controller.AudioSettings),
            FrameFit.Value, Math.Max(1, SupersampleFactor.Value), SizeLimit, LoudnessTarget);
        var chapters = new SentExportChapters(CollectChapters(), SceneName);
        if (_editor.Elsewhere is { } elsewhere)
            return new SentExportRequest(Id, computer, file, Model.Id.Value, new SceneThere(elsewhere.Describe(Range.Value)), settings, chapters);

        IReadOnlySet<string> sources = ExportSourceValidator.CollectRenderableSources(
            Model, Range.Value is { } range ? ExportRange.From(Model, range) : ExportRange.From(Model), controller.IsVideoEnabled, controller.IsAudioEnabled, controller.VideoSettings.FrameRate.Value);
        var scene = new SceneToSend(
            SceneSnapshot.Capture(Model), Range.Value, _editor.GetRequiredService<Beutl.Media.FontManager>(),
            Model.FindHierarchicalParent<Project>()?.MinAppVersion ?? FileFormat.Floor);
        EnsureNoSourceIsMissing(await Task.Run(() => ExportSourceValidator.GetMissingPaths(sources), cancellationToken));
        return new SentExportRequest(Id, computer, file, Model.Id.Value, scene, settings, chapters);
    }

    private string SceneName => Model.Uri is { } uri ? Path.GetFileNameWithoutExtension(uri.LocalPath) : Model.Name.Value;

    // Those of the scene as it is now, as the export takes a copy of the rest too.
    private ExportChapter[] CollectChapters() => ChapterMarkers.Value is { } choices
        ? ExportChapter.FromMarkers(Model, Range.Value is { } range ? ExportRange.From(Model, range) : ExportRange.From(Model), choices)
        : [];

    private void ReportChapters(ExportChapter[] chapters, bool areMissing)
    {
        if (areMissing) Notifications.ShowWarning(ExportStrings.Title, ExportStrings.Chapters_NotAdded);
        else if (chapters.Length > 0) _writtenChapters = ExportChapter.ToList(chapters);
    }

    // An output that an earlier version saved can lack some.
    private void EnsureHasSettings(
        [NotNull] string? destinationFile, [NotNull] ControllableEncodingExtension? encoder, [NotNull] EncodingController? controller)
    {
        if (destinationFile == null)
            throw ReportMissingSetting(Strings.Output_DestinationMissing, nameof(DestinationFile));
        if (encoder == null)
            throw ReportMissingSetting(Strings.Output_EncoderMissing, nameof(SelectedEncoder));
        if (controller == null)
            throw new InvalidOperationException(MessageStrings.UnexpectedError);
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

    private void EnsureNoSourceIsUnopenable(IReadOnlyList<string> unopenableSources)
    {
        if (unopenableSources.Count > 0)
        {
            string message = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                ExportStrings.UnopenableMedia,
                Path.GetFileName(unopenableSources[0]));
            Notifications.ShowError(ExportStrings.FailedTitle, message);
            _logger.LogWarning(
                "Encoding blocked because {UnopenableSourceCount} referenced source file(s) cannot be opened. First unopenable source: {UnopenableSource}",
                unopenableSources.Count,
                unopenableSources[0]);
            throw CreateReportedFailure(message);
        }
    }

    private void ReportEncodingFailure(Exception ex)
    {
        Notifications.ShowError(ExportStrings.FailedTitle, ExportFailures.Describe(ex) ?? ex.Message);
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

    string? IOutputRunReport.DescribeFailure(Exception failure) => ExportFailures.Describe(failure);

    string? IOutputRunReport.DescribeDetail(Exception failure) => (failure as SentExportException)?.Detail;

    private static Exception CreateReportedFailure(string message)
    {
        var failure = new InvalidOperationException(message);
        OutputFailureReporting.MarkFailureAsReported(failure);
        return failure;
    }

    internal void ClearEditViewModelCaches()
    {
        // Every editor of every window shares one frame cache budget, so clearing it for this export
        // makes room in the background tabs and in the other windows too.
        _editor.EditorService.ClearAllEditorCaches();
        // An export prepares on a worker, and the tabs change on the UI thread.
        EditViewModel[] editors = Dispatcher.UIThread.Invoke(() => _editor.EditorService.TabItems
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

    private void LogEncodingSettings(ControllableEncodingExtension encoder, SceneExport settings)
    {
        _logger.LogInformation("Encoding settings:");
        _logger.LogInformation("SelectedEncoder: {SelectedEncoder}", encoder.Name);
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
        WriteChapterMarkers(json);
        if (Computer is { } computer)
        {
            json[nameof(Computer)] = new JsonObject
            {
                [nameof(ExportComputer.Key)] = computer.Key.Value,
                [nameof(ExportComputer.Name)] = computer.Name,
                [nameof(Id)] = Id,
            };
        }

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
        if (Loudness.Value is { } loudness) json[nameof(Loudness)] = loudness;
        if (PeakLimit.Value != Editor.Services.LoudnessTarget.DefaultPeakLimitDb) json[nameof(PeakLimit)] = PeakLimit.Value;
    }

    // Of the markers of this scene, so a preset does not have it.
    private void WriteChapterMarkers(JsonObject json)
    {
        if (ChapterMarkers.Value is not { } choices) return;

        json[nameof(ChapterMarkers)] = new JsonObject(choices.Select(choice => KeyValuePair.Create(choice.Key.ToString(), (JsonNode?)choice.Value)));
    }

    private static Dictionary<Guid, bool>? ReadChapterMarkers(JsonObject json)
    {
        if (json[nameof(ChapterMarkers)] is not JsonObject choices) return null;

        var read = new Dictionary<Guid, bool>();
        foreach ((string id, JsonNode? isChosen) in choices)
            if (Guid.TryParse(id, out Guid marker) && isChosen is JsonValue value && value.TryGetValue(out bool chosen)) read[marker] = chosen;
        return read;
    }

    public void ReadFromJson(JsonObject json)
    {
        ReadFromJsonCore(json, false);
    }

    private void ReadFromJsonCore(JsonObject json, bool applyingPreset)
    {
        if (DestinationFile.Value == null && applyingPreset && Model.Uri is { LocalPath: { } path })
        {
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
            && _editor.GetRequiredService<ExtensionProvider>().GetExtensions<ControllableEncodingExtension>()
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
            ChapterMarkers.Value = ReadChapterMarkers(json);
            Computer = null;
            if (json[nameof(Computer)] is JsonObject computer
                && computer.TryGetPropertyValueAsJsonValue(nameof(ExportComputer.Key), out string? value) && RemotePublicKey.TryParse(value, out RemotePublicKey? key)
                && computer.TryGetPropertyValueAsJsonValue(nameof(ExportComputer.Name), out string? computerName))
            {
                Computer = new ExportComputer(key, computerName);
                if (computer.TryGetPropertyValueAsJsonValue(nameof(Id), out Guid id)) Id = id;
            }
        }

        FrameFit.Value = json.TryGetPropertyValueAsJsonValue(nameof(FrameFit), out string? fit) && Enum.TryParse(fit, out FrameFitMode mode)
            ? mode
            : FrameFitMode.Letterbox;
        Loudness.Value = json.TryGetPropertyValueAsJsonValue(nameof(Loudness), out double loudness) && Editor.Services.LoudnessTarget.IsLoudness(loudness)
            ? loudness
            : null;
        PeakLimit.Value = json.TryGetPropertyValueAsJsonValue(nameof(PeakLimit), out double limitOfPeaks) && Editor.Services.LoudnessTarget.IsPeakLimit(limitOfPeaks)
            ? limitOfPeaks
            : Editor.Services.LoudnessTarget.DefaultPeakLimitDb;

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
