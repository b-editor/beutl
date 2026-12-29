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

    // They are listed in the settings from the start, where they can also be installed ahead.
    public void Register()
    {
        if (!runtime.IsAvailable)
            return;
        _runtimeInstaller = components.Register(runtime);
        _modelInstaller = components.Register(model);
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
        {
            if (installer?.EnsureInstalledAsync(cancellationToken).GetAwaiter().GetResult().Failure is { } failure)
                throw new BackgroundMatteException($"{installer.Component.DisplayName} could not be installed. {failure.Message}");
        }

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
        if (runtime.InstalledDirectory is not { } directory || model.InstalledFile is not { } file)
            return null;

        OnnxRuntimeLibrary.Load(directory);
        runtime.MarkUsed();
        return _biRefNet = new BiRefNetModel(file, new MatteDeviceChoice(Path.Combine(cacheFolder, "device.txt")));
    }
}
