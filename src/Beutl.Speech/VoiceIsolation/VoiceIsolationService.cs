using Beutl.Audio.VoiceIsolation;
using Beutl.Logging;
using Beutl.Matting;
using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;

namespace Beutl.Speech.VoiceIsolation;

/// <summary>Isolates voices for the effect that reduces noise, on this computer alone.</summary>
/// <remarks>The model stays in memory once it is used, as playback may need it at any moment until the application ends.</remarks>
public sealed class VoiceIsolationService : IVoiceIsolationProvider
{
    private static readonly ILogger s_logger = Log.CreateLogger<VoiceIsolationService>();
    private readonly Lock _lock = new();
    // Null where there is no ONNX Runtime, as for Macs with an Intel processor.
    private readonly ModelInstallation? _installation;
    private DpdfNetModel? _model;
    private bool _cannotLoad;
    private bool _isReady;

    private VoiceIsolationService(ModelInstallation? installation)
    {
        _installation = installation;
        if (installation == null)
            return;

        _isReady = installation.GetStatus().State == ModelState.Ready;
        installation.StatusChanged += OnStatusChanged;
    }

    /// <summary>Raised on any thread when <see cref="GetModelStatus"/> says something else.</summary>
    public event Action? ModelStatusChanged;

    /// <summary>Raised on any thread once the voices are isolated of what was left as it is until then.</summary>
    public event Action? Ready;

    /// <summary>Whether this computer can isolate voices at all.</summary>
    public bool IsAvailable => _installation != null;

    /// <summary>Creates the provider for a <see cref="DecoderRegistry"/>. Its model is listed among the components from the start.</summary>
    /// <param name="components">Has ONNX Runtime already, which the removal of backgrounds registers.</param>
    public static VoiceIsolationService Create(RuntimeComponentManager components)
    {
        ArgumentNullException.ThrowIfNull(components);
        return Create(components, BeutlEnvironment.GetHomeDirectoryPath());
    }

    internal static VoiceIsolationService Create(RuntimeComponentManager components, string homeDirectory)
    {
        var model = new VoiceModelComponent(homeDirectory);
        return new VoiceIsolationService(ModelInstallation.Create(components, model, model.DownloadSize, () => model.InstalledDirectory));
    }

    /// <summary>Makes it the one that <paramref name="decoders"/> gives to the effects.</summary>
    public void RegisterTo(DecoderRegistry decoders)
    {
        ArgumentNullException.ThrowIfNull(decoders);
        decoders.VoiceIsolation = this;
    }

    /// <summary>Whether the model is there, or how far its download is.</summary>
    public ModelStatus GetModelStatus()
    {
        ModelStatus status = _installation?.GetStatus() ?? new ModelStatus(ModelState.Missing, 0, 0);
        return _cannotLoad && status.State == ModelState.Ready ? status with { State = ModelState.Failed } : status;
    }

    /// <summary>Has the model downloaded because something needs it, but not once the user has stopped that.</summary>
    public void Start() => _installation?.Start();

    /// <summary>Has the model downloaded for the user, also after they have stopped it or it failed.</summary>
    public void Download()
    {
        lock (_lock)
            _cannotLoad = false;
        _ = _installation?.InstallAsync(CancellationToken.None);
    }

    /// <summary>Stops the download for the user. It does not start again without them.</summary>
    public void StopDownload() => _installation?.Cancel();

    bool IVoiceIsolationProvider.IsReady => GetModelStatus().State == ModelState.Ready;

    IVoiceIsolator? IVoiceIsolationProvider.TryCreate() => TryLoad() is { } model ? new DpdfNetIsolator(model) : null;

    async Task IVoiceIsolationProvider.PrepareAsync(IProgress<VoiceIsolationProgress>? progress, CancellationToken cancellationToken)
    {
        // Without it the sound stays as it is, which the preview has told.
        if (_installation == null || TryLoad() != null)
            return;

        void Report()
        {
            if (_installation.GetStatus() is { State: ModelState.Downloading } status)
                progress?.Report(new VoiceIsolationProgress(status.BytesDone, status.BytesTotal));
        }

        _installation.StatusChanged += Report;
        try
        {
            if (!await _installation.InstallAsync(cancellationToken).ConfigureAwait(false))
                throw new VoiceIsolationException($"The model could not be installed. {_installation.GetStatus().Failure?.Message}");
        }
        finally
        {
            _installation.StatusChanged -= Report;
        }

        if (TryLoad() == null)
            throw new VoiceIsolationException("The model could not be loaded.");
    }

    private DpdfNetModel? TryLoad()
    {
        if (_installation == null)
            return null;

        lock (_lock)
        {
            if (_model != null || _cannotLoad)
                return _model;
            if (_installation.GetStatus().State != ModelState.Ready)
            {
                _installation.Start();
                return null;
            }

            try
            {
                string file = Path.Combine(_installation.Load(), VoiceModelComponent.ModelFile);
                return _model = new DpdfNetModel(OnnxRuntimeLibrary.CreateSingleThreadedSession(file));
            }
            catch (Exception ex) when (ex is OnnxRuntimeException or InvalidOperationException or IOException or DllNotFoundException or BadImageFormatException)
            {
                s_logger.LogError(ex, "The model that isolates voices could not be loaded");
                _cannotLoad = true;
            }
        }

        ModelStatusChanged?.Invoke();
        return null;
    }

    private void OnStatusChanged()
    {
        bool isReady = _installation!.GetStatus().State == ModelState.Ready;
        bool hasCome;
        lock (_lock)
        {
            hasCome = isReady && !_isReady;
            _isReady = isReady;
        }

        ModelStatusChanged?.Invoke();
        if (hasCome)
            Ready?.Invoke();
    }
}
