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

    // They are listed in the settings from the start, where they can also be installed ahead.
    public void Register()
    {
        if (!_runtime.IsAvailable)
            return;
        _runtimeInstaller = components.Register(_runtime);
        _modelInstaller = components.Register(_model);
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

        // One after the other would show the second download only once the first is done.
        _runtimeInstaller?.Start();
        _modelInstaller?.Start();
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

    public void Dispose()
    {
        _vision?.Dispose();
        _biRefNet?.Dispose();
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
