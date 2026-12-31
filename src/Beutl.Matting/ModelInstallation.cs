using Beutl.RuntimeComponents;

namespace Beutl.Matting;

/// <summary>Whether the models of a feature are there.</summary>
public enum ModelState
{
    /// <summary>They have to be downloaded first.</summary>
    Missing,

    /// <summary>They are being downloaded.</summary>
    Downloading,

    /// <summary>The download failed.</summary>
    Failed,

    /// <summary>They are there.</summary>
    Ready,
}

/// <summary>How far the download of the models is.</summary>
public readonly record struct ModelStatus(ModelState State, long BytesDone, long BytesTotal, RuntimeComponentFailure? Failure = null);

// What a feature has to download before it can start: its models, and ONNX Runtime, which others may have brought already.
internal sealed class ModelInstallation
{
    private readonly RuntimeComponentInstaller _runtimeInstaller;
    private readonly RuntimeComponentInstaller _modelInstaller;
    private readonly OnnxRuntimeComponent _runtime;
    private readonly long _modelSize;
    private readonly Func<string?> _findModel;
    private readonly Lock _lock = new();
    // How many wait for the downloads, and which of these the first of them started.
    private int _waiting;
    private bool _hasStartedModel;
    private bool _hasStartedRuntime;
    // Whether Start has the runtime on its way, and not something else that goes on needing it.
    private bool _isRuntimeStarted;

    private ModelInstallation(
        RuntimeComponentInstaller runtimeInstaller, OnnxRuntimeComponent runtime, RuntimeComponentInstaller modelInstaller, long modelSize, Func<string?> findModel)
    {
        _runtimeInstaller = runtimeInstaller;
        _runtime = runtime;
        _modelInstaller = modelInstaller;
        _modelSize = modelSize;
        _findModel = findModel;
        _runtimeInstaller.StatusChanged += _ => StatusChanged?.Invoke();
        _modelInstaller.StatusChanged += _ => StatusChanged?.Invoke();
    }

    // Raised on any thread.
    public event Action? StatusChanged;

    // Null where there is no ONNX Runtime, as for Macs with an Intel processor. findModel gives the folder of the installed models.
    public static ModelInstallation? Create(RuntimeComponentManager components, RuntimeComponent model, long modelSize, Func<string?> findModel)
        => components.Find("onnxruntime") is { Component: OnnxRuntimeComponent runtime } installer
            ? new ModelInstallation(installer, runtime, components.Register(model), modelSize, findModel)
            : null;

    public ModelStatus GetStatus()
    {
        bool hasRuntime = _runtime.InstalledDirectory != null;
        bool hasModel = _findModel() != null;
        long total = (hasRuntime ? 0 : _runtime.DownloadSize) + (hasModel ? 0 : _modelSize);
        if (hasRuntime && hasModel)
            return new ModelStatus(ModelState.Ready, total, total);

        long done = 0;
        bool isBusy = false;
        RuntimeComponentFailure? failure = null;
        foreach ((RuntimeComponentInstaller installer, bool isThere) in new[] { (_runtimeInstaller, hasRuntime), (_modelInstaller, hasModel) })
        {
            if (isThere)
                continue;
            RuntimeComponentStatus status = installer.Status;
            isBusy |= status.IsBusy || installer.IsRunning;
            failure ??= status.Failure;
            if (status.Progress is { Stage: RuntimeComponentInstallStage.Downloading } progress)
                done += progress.BytesDone;
        }

        return new ModelStatus(
            isBusy ? ModelState.Downloading
                : failure is { Kind: not RuntimeComponentFailureKind.Declined } ? ModelState.Failed : ModelState.Missing,
            done, total, failure);
    }

    // Returns whether everything is there. When the last that waits for it is canceled, the downloads that were started for them stop.
    public async Task<bool> InstallAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            // Either may be on its way already for something that goes on needing it, such as the user or the removal of a background.
            if (_waiting++ == 0)
                (_hasStartedModel, _hasStartedRuntime) = (!_modelInstaller.IsRunning, !_runtimeInstaller.IsRunning);
        }

        try
        {
            // Both at once, so that the size of the download is known from the start.
            await Task.WhenAll(
                _runtimeInstaller.InstallAsync(reinstall: false, cancellationToken),
                _modelInstaller.InstallAsync(reinstall: false, cancellationToken)).ConfigureAwait(false);
        }
        finally
        {
            var stopped = new List<RuntimeComponentInstaller>();
            lock (_lock)
            {
                // Only the waiting has ended. This is not registered with the token: the waits are registered later and so end first, which
                // could take the registration back before its turn.
                if (--_waiting == 0 && cancellationToken.IsCancellationRequested)
                {
                    if (_hasStartedModel)
                        stopped.Add(_modelInstaller);
                    if (_hasStartedRuntime)
                        stopped.Add(_runtimeInstaller);
                    stopped.ForEach(static installer => installer.Cancel());
                }
            }

            // Until then, who starts anew would join what is about to end, and be told that it failed. After Cancel, this starts nothing.
            foreach (RuntimeComponentInstaller installer in stopped)
                await installer.EnsureInstalledAsync(CancellationToken.None).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return GetStatus().State == ModelState.Ready;
    }

    // Has what is missing downloaded for something that goes on without it for now, and so can ask again and again. Nothing starts once
    // the user has stopped it, and after a failure only when a while has passed.
    public void Start()
    {
        lock (_lock)
        {
            if (_runtime.InstalledDirectory == null)
            {
                // Asked again while it comes, it still is the one that was started here.
                bool wasRunning = _runtimeInstaller.IsRunning;
                bool isInstalling = _runtimeInstaller.Start().IsInstalling;
                if (!wasRunning)
                    _isRuntimeStarted = isInstalling;
            }

            if (_findModel() == null)
                _modelInstaller.Start();
        }
    }

    // Stops the downloads for the user.
    public void Cancel()
    {
        lock (_lock)
        {
            _modelInstaller.Cancel();
            if (_isRuntimeStarted || (_waiting > 0 && _hasStartedRuntime))
                _runtimeInstaller.Cancel();
            _isRuntimeStarted = false;
        }
    }

    // Loads ONNX Runtime, and gives the folder of the models.
    public string Load()
    {
        if (_findModel() is not { } models || _runtime.InstalledDirectory is not { } runtime)
            throw new InvalidOperationException("The models are not installed.");

        OnnxRuntimeLibrary.Load(runtime);
        _runtime.MarkUsed();
        return models;
    }
}
