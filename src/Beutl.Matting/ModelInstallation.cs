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

    // Returns whether everything is there. Canceling it stops the downloads that it started.
    public async Task<bool> InstallAsync(CancellationToken cancellationToken)
    {
        // Either may be on its way already for something that goes on needing it, such as another scene or the removal of a background.
        bool isModelShared = _modelInstaller.IsRunning;
        bool isRuntimeShared = _runtimeInstaller.IsRunning;
        try
        {
            // Both at once, so that the size of the download is known from the start.
            await Task.WhenAll(
                _runtimeInstaller.InstallAsync(reinstall: false, cancellationToken),
                _modelInstaller.InstallAsync(reinstall: false, cancellationToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only the waiting has ended. This is not registered with the token: the waits are registered later and so end first, which could
            // take the registration back before its turn.
            if (!isModelShared)
                _modelInstaller.Cancel();
            if (!isRuntimeShared)
                _runtimeInstaller.Cancel();
            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
        ModelState state = GetStatus().State;
        // What had started the download has stopped it, and this still needs it.
        if (state == ModelState.Missing && (isModelShared || isRuntimeShared))
            return await InstallAsync(cancellationToken).ConfigureAwait(false);

        return state == ModelState.Ready;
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
