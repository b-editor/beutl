using Beutl.Media.Mattes;
using Beutl.RuntimeComponents;

namespace Beutl.Matting;

// The model of macOS, and the one that is downloaded for everything else.
internal sealed class MatteModels(
    RuntimeComponentManager components, string cacheFolder, OnnxRuntimeComponent runtime, BackgroundModelComponent model) : IMatteModelSource
{
    private RuntimeComponentInstaller? _runtimeInstaller;
    private RuntimeComponentInstaller? _modelInstaller;
    private VisionModel? _vision;
    private BiRefNetModel? _biRefNet;
    // What the download that goes on has to fetch, so that its size stays the same when one of the two is done.
    private readonly Lock _downloadLock = new();
    private readonly Dictionary<RuntimeComponentInstaller, long> _downloaded = [];
    private bool _needsRuntime;
    private bool _needsModel;

    public event Action? DownloadChanged;

    // They are listed in the settings from the start, where they can also be installed ahead.
    public void Register()
    {
        if (!runtime.IsAvailable)
            return;
        _runtimeInstaller = components.Register(runtime);
        _modelInstaller = components.Register(model);
        Observe(_runtimeInstaller);
        Observe(_modelInstaller);
    }

    public string? GetName(BackgroundRemovalAccuracy accuracy)
    {
        if (accuracy == BackgroundRemovalAccuracy.Standard && VisionModel.IsSupported)
            return MatteModelNames.Vision;
        if (_runtimeInstaller == null)
            return VisionModel.IsSupported ? MatteModelNames.Vision : null;
        return accuracy == BackgroundRemovalAccuracy.High ? MatteModelNames.BiRefNet : MatteModelNames.BiRefNetForStandard;
    }

    public IMatteModel? TryGet(string name)
    {
        if (name == MatteModelNames.Vision)
            return _vision ??= new VisionModel();
        if (TryOpen() is { } opened)
            return opened;

        Start(isAskedFor: false);
        return null;
    }

    public IMatteModel Get(string name, CancellationToken cancellationToken)
    {
        if (TryGet(name) is { } there)
            return there;

        foreach (RuntimeComponentInstaller? installer in (RuntimeComponentInstaller?[])[_runtimeInstaller, _modelInstaller])
        {
            if (installer?.EnsureInstalledAsync(cancellationToken).GetAwaiter().GetResult().Failure is { } failure)
                throw new BackgroundMatteException($"{installer.Component.DisplayName} could not be installed. {failure.Message}");
        }

        return TryOpen() ?? throw new BackgroundMatteException("The model that finds the subjects could not be installed.");
    }

    public MatteModelDownload GetDownload(string name)
    {
        if (name == MatteModelNames.Vision || IsInstalled)
            return MatteModelDownload.Ready;
        if (_runtimeInstaller == null || _modelInstaller == null)
            return new MatteModelDownload(MatteModelDownloadState.Missing);

        RuntimeComponentStatus runtimeStatus = _runtimeInstaller.Status;
        RuntimeComponentStatus modelStatus = _modelInstaller.Status;
        (long done, long total) = MeasureDownload();
        // The status of one that has just started is still that of before, which can be a failure.
        if (runtimeStatus.IsBusy || modelStatus.IsBusy || _runtimeInstaller.IsRunning || _modelInstaller.IsRunning)
            return new MatteModelDownload(MatteModelDownloadState.Downloading, done, total);
        if ((runtimeStatus.Failure ?? modelStatus.Failure) is { } failure)
            return new MatteModelDownload(MatteModelDownloadState.Failed, done, total, failure);
        return new MatteModelDownload(MatteModelDownloadState.Missing, done, total);
    }

    public MatteModelDownload Download(string name, bool isAskedFor)
    {
        if (name == MatteModelNames.Vision || IsInstalled)
            return MatteModelDownload.Ready;
        if (_runtimeInstaller == null || _modelInstaller == null)
            return new MatteModelDownload(MatteModelDownloadState.Missing);

        (RuntimeComponentResult runtimeResult, RuntimeComponentResult modelResult) = Start(isAskedFor);
        (long done, long total) = MeasureDownload();
        if (runtimeResult.IsInstalling || modelResult.IsInstalling)
            return new MatteModelDownload(MatteModelDownloadState.Downloading, done, total);
        // One that the user canceled is declined, which is no failure.
        RuntimeComponentFailure? failure = new[] { runtimeResult.Failure, modelResult.Failure }
            .FirstOrDefault(failure => failure is { Kind: not RuntimeComponentFailureKind.Declined });
        return failure != null
            ? new MatteModelDownload(MatteModelDownloadState.Failed, done, total, failure)
            : GetDownload(name);
    }

    public void CancelDownload(string name)
    {
        if (name == MatteModelNames.Vision)
            return;
        _runtimeInstaller?.Cancel();
        _modelInstaller?.Cancel();
    }

    public void Dispose()
    {
        _vision?.Dispose();
        _biRefNet?.Dispose();
    }

    private bool IsInstalled => runtime.InstalledDirectory != null && model.InstalledFile != null;

    // One after the other would show the second download only once the first is done.
    private (RuntimeComponentResult Runtime, RuntimeComponentResult Model) Start(bool isAskedFor)
    {
        lock (_downloadLock)
        {
            _needsRuntime |= runtime.InstalledDirectory == null;
            _needsModel |= model.InstalledFile == null;
        }

        return (Start(_runtimeInstaller, isAskedFor), Start(_modelInstaller, isAskedFor));
    }

    private static RuntimeComponentResult Start(RuntimeComponentInstaller? installer, bool isAskedFor)
    {
        if (installer == null)
            return default;
        if (!isAskedFor)
            return installer.Start();

        Task<RuntimeComponentResult> installing = installer.InstallAsync(reinstall: false, CancellationToken.None);
        return installing.IsCompleted ? installing.GetAwaiter().GetResult() : new RuntimeComponentResult(false, IsInstalling: true);
    }

    private void Observe(RuntimeComponentInstaller installer)
    {
        installer.StatusChanged += status =>
        {
            if (status is { State: RuntimeComponentState.Installing, Progress: { Stage: RuntimeComponentInstallStage.Downloading } progress })
            {
                lock (_downloadLock)
                    _downloaded[installer] = progress.BytesDone;
            }

            if (IsInstalled)
            {
                lock (_downloadLock)
                {
                    _needsRuntime = _needsModel = false;
                    _downloaded.Clear();
                }
            }

            DownloadChanged?.Invoke();
        };
        installer.Installed += () => DownloadChanged?.Invoke();
    }

    // Both downloads together, as far as one is fetched.
    private (long Done, long Total) MeasureDownload()
    {
        lock (_downloadLock)
        {
            // The settings can have started one of them as well.
            _needsRuntime |= runtime.InstalledDirectory == null;
            _needsModel |= model.InstalledFile == null;
            long done = 0;
            long total = 0;
            if (_needsRuntime)
                Add(_runtimeInstaller!, runtime.DownloadSize, runtime.InstalledDirectory != null);
            if (_needsModel)
                Add(_modelInstaller!, BackgroundModelComponent.DownloadSize, model.InstalledFile != null);
            return (done, total);

            void Add(RuntimeComponentInstaller installer, long size, bool isInstalled)
            {
                total += size;
                done += isInstalled ? size : Math.Min(size, _downloaded.GetValueOrDefault(installer));
            }
        }
    }

    private BiRefNetModel? TryOpen()
    {
        if (_biRefNet != null)
            return _biRefNet;
        if (runtime.InstalledDirectory is not { } directory || model.InstalledFile is not { } file)
            return null;

        OnnxRuntimeLibrary.Load(directory);
        runtime.MarkUsed();
        return _biRefNet = new BiRefNetModel(file, new MatteDeviceChoice(Path.Combine(cacheFolder, "device.txt")));
    }
}
