using Beutl.Media.Mattes;
using Beutl.RuntimeComponents;

namespace Beutl.Matting;

// The model of macOS, and the one that is downloaded for everything else.
internal sealed class MatteModels(RuntimeComponentManager components, string cacheFolder) : IMatteModelSource
{
    private readonly OnnxRuntimeComponent _runtime = new();
    private readonly BackgroundModelComponent _model = new();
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
        if (!_runtime.IsAvailable)
            return;
        _runtimeInstaller = components.Register(_runtime);
        _modelInstaller = components.Register(_model);
        Observe(_runtimeInstaller);
        Observe(_modelInstaller);
    }

    public string? GetName(BackgroundRemovalAccuracy accuracy)
    {
        if (accuracy == BackgroundRemovalAccuracy.Standard && VisionModel.IsSupported)
            return MatteModelNames.Vision;
        return _runtimeInstaller != null ? MatteModelNames.BiRefNet : VisionModel.IsSupported ? MatteModelNames.Vision : null;
    }

    public bool CanRun(string name)
        => name == MatteModelNames.Vision ? VisionModel.IsSupported : _runtimeInstaller != null;

    public IMatteModel? TryGet(string name)
    {
        if (name == MatteModelNames.Vision)
            return _vision ??= new VisionModel();
        if (TryOpen() is { } model)
            return model;

        Start(isAskedFor: false);
        return null;
    }

    public IMatteModel Get(string name, CancellationToken cancellationToken)
    {
        if (TryGet(name) is { } there)
            return there;

        foreach (RuntimeComponentInstaller? installer in (RuntimeComponentInstaller?[])[_runtimeInstaller, _modelInstaller])
            installer?.EnsureInstalledAsync(cancellationToken).GetAwaiter().GetResult();
        return TryOpen() ?? throw new BackgroundMatteException("The model that finds the subjects could not be installed.");
    }

    public MatteModelDownload GetDownload(string name)
    {
        if (name == MatteModelNames.Vision || IsInstalled)
            return MatteModelDownload.Ready;
        if (_runtimeInstaller == null || _modelInstaller == null)
            return new MatteModelDownload(MatteModelDownloadState.Missing);

        RuntimeComponentStatus runtime = _runtimeInstaller.Status;
        RuntimeComponentStatus model = _modelInstaller.Status;
        (long done, long total) = MeasureDownload();
        if (runtime.IsBusy || model.IsBusy)
            return new MatteModelDownload(MatteModelDownloadState.Downloading, done, total);
        if ((runtime.Failure ?? model.Failure) is { } failure)
            return new MatteModelDownload(MatteModelDownloadState.Failed, done, total, failure);
        return new MatteModelDownload(MatteModelDownloadState.Missing, done, total);
    }

    public MatteModelDownload Download(string name, bool isAskedFor)
    {
        if (name == MatteModelNames.Vision || IsInstalled)
            return MatteModelDownload.Ready;
        if (_runtimeInstaller == null || _modelInstaller == null)
            return new MatteModelDownload(MatteModelDownloadState.Missing);

        (RuntimeComponentResult runtime, RuntimeComponentResult model) = Start(isAskedFor);
        (long done, long total) = MeasureDownload();
        if (runtime.IsInstalling || model.IsInstalling)
            return new MatteModelDownload(MatteModelDownloadState.Downloading, done, total);
        // One that the user canceled is declined, which is no failure.
        RuntimeComponentFailure? failure = new[] { runtime.Failure, model.Failure }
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

    private bool IsInstalled => _runtime.InstalledDirectory != null && _model.InstalledFile != null;

    // One after the other would show the second download only once the first is done.
    private (RuntimeComponentResult Runtime, RuntimeComponentResult Model) Start(bool isAskedFor)
    {
        lock (_downloadLock)
        {
            _needsRuntime |= _runtime.InstalledDirectory == null;
            _needsModel |= _model.InstalledFile == null;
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
            long done = 0;
            long total = 0;
            if (_needsRuntime)
                Add(_runtimeInstaller!, _runtime.DownloadSize, _runtime.InstalledDirectory != null);
            if (_needsModel)
                Add(_modelInstaller!, BackgroundModelComponent.DownloadSize, _model.InstalledFile != null);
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
        if (_runtime.InstalledDirectory is not { } directory || _model.InstalledFile is not { } file)
            return null;

        OnnxRuntimeLibrary.Load(directory);
        _runtime.MarkUsed();
        return _biRefNet = new BiRefNetModel(file, new MatteDeviceChoice(Path.Combine(cacheFolder, "device.txt")));
    }
}
