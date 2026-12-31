using Beutl.Media.Mattes;
using Beutl.RuntimeComponents;

namespace Beutl.Matting;

// The model of macOS, and those that are downloaded.
internal sealed class MatteModels(
    RuntimeComponentManager components, string cacheFolder, OnnxRuntimeComponent runtime, BackgroundModelComponent model,
    SubjectTrackerComponent? tracker = null) : IMatteModelSource
{
    private RuntimeComponentInstaller? _runtimeInstaller;
    private RuntimeComponentInstaller? _modelInstaller;
    private RuntimeComponentInstaller? _trackerInstaller;
    private VisionModel? _vision;
    private BiRefNetModel? _biRefNet;
    private EdgeTamModel? _edgeTam;
    // What the downloads that go on have to fetch, so that their size stays the same when one of them is done.
    private readonly Lock _downloadLock = new();
    private readonly Dictionary<RuntimeComponentInstaller, long> _downloaded = [];
    private readonly HashSet<RuntimeComponentInstaller> _needed = [];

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
        if (tracker != null)
        {
            _trackerInstaller = components.Register(tracker);
            Observe(_trackerInstaller);
        }
    }

    public string? GetName(BackgroundRemovalAccuracy accuracy)
    {
        if (accuracy == BackgroundRemovalAccuracy.Standard && VisionModel.IsSupported)
            return MatteModelNames.Vision;
        if (_runtimeInstaller == null)
            return VisionModel.IsSupported ? MatteModelNames.Vision : null;
        return accuracy == BackgroundRemovalAccuracy.High ? MatteModelNames.BiRefNet : MatteModelNames.BiRefNetForStandard;
    }

    public bool HasTracker => _trackerInstaller != null;

    public IMatteModel? TryGet(string name)
    {
        if (name == MatteModelNames.Vision)
            return _vision ??= new VisionModel();
        if (TryOpen() is { } opened)
            return opened;

        Start(name, isAskedFor: false);
        return null;
    }

    public IMatteModel Get(string name, CancellationToken cancellationToken)
    {
        if (TryGet(name) is { } there)
            return there;

        Install(name, cancellationToken);
        return TryOpen() ?? throw new BackgroundMatteException("The model that finds the subjects could not be installed.");
    }

    public ITrackerModel? TryGetTracker()
    {
        if (TryOpenTracker() is { } opened)
            return opened;

        Start(MatteModelNames.Tracker, isAskedFor: false);
        return null;
    }

    public ITrackerModel GetTracker(CancellationToken cancellationToken)
    {
        if (TryGetTracker() is { } there)
            return there;

        Install(MatteModelNames.Tracker, cancellationToken);
        return TryOpenTracker() ?? throw new BackgroundMatteException("The model that follows the subjects could not be installed.");
    }

    public MatteModelDownload GetDownload(string name)
    {
        if (IsInstalled(name))
            return MatteModelDownload.Ready;
        if (InstallersOf(name) is not { } installers)
            return new MatteModelDownload(MatteModelDownloadState.Missing);

        RuntimeComponentStatus[] statuses = [.. installers.Select(installer => installer.Status)];
        (long done, long total) = MeasureDownload(installers);
        // The status of one that has just started is still that of before, which can be a failure.
        if (statuses.Any(status => status.IsBusy) || installers.Any(installer => installer.IsRunning))
            return new MatteModelDownload(MatteModelDownloadState.Downloading, done, total);
        if (statuses.Select(status => status.Failure).FirstOrDefault(failure => failure != null) is { } failure)
            return new MatteModelDownload(MatteModelDownloadState.Failed, done, total, failure);
        return new MatteModelDownload(MatteModelDownloadState.Missing, done, total);
    }

    public MatteModelDownload Download(string name, bool isAskedFor)
    {
        if (IsInstalled(name))
            return MatteModelDownload.Ready;
        if (InstallersOf(name) is not { } installers)
            return new MatteModelDownload(MatteModelDownloadState.Missing);

        RuntimeComponentResult[] results = Start(name, isAskedFor);
        (long done, long total) = MeasureDownload(installers);
        if (results.Any(result => result.IsInstalling))
            return new MatteModelDownload(MatteModelDownloadState.Downloading, done, total);
        // One that the user canceled is declined, which is no failure.
        RuntimeComponentFailure? failure = results.Select(result => result.Failure)
            .FirstOrDefault(failure => failure is { Kind: not RuntimeComponentFailureKind.Declined });
        return failure != null
            ? new MatteModelDownload(MatteModelDownloadState.Failed, done, total, failure)
            : GetDownload(name);
    }

    public void CancelDownload(string name)
    {
        if (InstallersOf(name) is not { } installers)
            return;
        foreach (RuntimeComponentInstaller installer in installers)
        {
            // The runtime goes on while another model that needs it is downloaded.
            if (installer != _runtimeInstaller)
                installer.Cancel();
        }

        if (installers.Contains(_runtimeInstaller)
            && (_modelInstaller == null || installers.Contains(_modelInstaller) || !_modelInstaller.Status.IsBusy)
            && (_trackerInstaller == null || installers.Contains(_trackerInstaller) || !_trackerInstaller.Status.IsBusy))
        {
            _runtimeInstaller!.Cancel();
        }
    }

    public void Dispose()
    {
        _vision?.Dispose();
        _biRefNet?.Dispose();
        _edgeTam?.Dispose();
    }

    // What a model needs, the runtime among it, or null where this computer cannot install it. Vision comes with macOS.
    private RuntimeComponentInstaller[]? InstallersOf(string name)
    {
        var installers = new List<RuntimeComponentInstaller?>();
        foreach (string part in name.Split('+'))
        {
            if (part == MatteModelNames.Vision)
                continue;
            installers.Add(part == MatteModelNames.Tracker ? _trackerInstaller : _modelInstaller);
        }

        if (installers.Count > 0)
            installers.Insert(0, _runtimeInstaller);
        return installers.Contains(null) ? null : [.. installers.Distinct()!];
    }

    private bool IsInstalled(string name)
        => name.Split('+').All(part => part == MatteModelNames.Vision
            || (runtime.InstalledDirectory != null
                && (part == MatteModelNames.Tracker ? tracker?.InstalledDirectory != null : model.InstalledFile != null)));

    private bool IsInstalled(RuntimeComponentInstaller installer)
        => installer == _runtimeInstaller ? runtime.InstalledDirectory != null
            : installer == _modelInstaller ? model.InstalledFile != null
            : tracker?.InstalledDirectory != null;

    private long GetSize(RuntimeComponentInstaller installer)
        => installer == _runtimeInstaller ? runtime.DownloadSize
            : installer == _modelInstaller ? BackgroundModelComponent.DownloadSize
            : SubjectTrackerComponent.DownloadSize;

    private void Install(string name, CancellationToken cancellationToken)
    {
        foreach (RuntimeComponentInstaller installer in InstallersOf(name) ?? [])
        {
            if (installer.EnsureInstalledAsync(cancellationToken).GetAwaiter().GetResult().Failure is { } failure)
                throw new BackgroundMatteException($"{installer.Component.DisplayName} could not be installed. {failure.Message}");
        }
    }

    // One after the other would show the second download only once the first is done.
    private RuntimeComponentResult[] Start(string name, bool isAskedFor)
    {
        if (InstallersOf(name) is not { } installers)
            return [];

        Need(installers);
        return [.. installers.Where(installer => !IsInstalled(installer)).Select(installer => Start(installer, isAskedFor))];
    }

    private static RuntimeComponentResult Start(RuntimeComponentInstaller installer, bool isAskedFor)
    {
        if (!isAskedFor)
            return installer.Start();

        Task<RuntimeComponentResult> installing = installer.InstallAsync(reinstall: false, CancellationToken.None);
        return installing.IsCompleted ? installing.GetAwaiter().GetResult() : new RuntimeComponentResult(false, IsInstalling: true);
    }

    private void Need(IEnumerable<RuntimeComponentInstaller> installers)
    {
        lock (_downloadLock)
        {
            foreach (RuntimeComponentInstaller installer in installers)
            {
                if (!IsInstalled(installer))
                    _needed.Add(installer);
            }
        }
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

            lock (_downloadLock)
            {
                if (_needed.All(IsInstalled))
                {
                    _needed.Clear();
                    _downloaded.Clear();
                }
            }

            DownloadChanged?.Invoke();
        };
        installer.Installed += () => DownloadChanged?.Invoke();
    }

    // The downloads together, as far as they are fetched.
    private (long Done, long Total) MeasureDownload(RuntimeComponentInstaller[] installers)
    {
        // The settings can have started one of them as well.
        Need(installers);
        lock (_downloadLock)
        {
            long done = 0;
            long total = 0;
            foreach (RuntimeComponentInstaller installer in installers.Where(_needed.Contains))
            {
                long size = GetSize(installer);
                total += size;
                done += IsInstalled(installer) ? size : Math.Min(size, _downloaded.GetValueOrDefault(installer));
            }

            return (done, total);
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

    private EdgeTamModel? TryOpenTracker()
    {
        if (_edgeTam != null)
            return _edgeTam;
        if (runtime.InstalledDirectory is not { } directory || tracker?.InstalledDirectory is not { } files)
            return null;

        OnnxRuntimeLibrary.Load(directory);
        runtime.MarkUsed();
        return _edgeTam = new EdgeTamModel(files, new MatteDeviceChoice(Path.Combine(cacheFolder, "tracker-device.txt")));
    }
}
