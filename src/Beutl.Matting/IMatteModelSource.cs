using Beutl.Media.Mattes;

namespace Beutl.Matting;

// The models that this computer can run.
internal interface IMatteModelSource : IDisposable
{
    // The model that finds the subjects here, or null where there is none.
    string? GetName(BackgroundRemovalAccuracy accuracy);

    bool CanRun(string name);

    // Starts what has to be downloaded first, and gives null meanwhile.
    IMatteModel? TryGet(string name);

    // Waits for the download. Throws BackgroundMatteException where the model cannot be had.
    IMatteModel Get(string name, CancellationToken cancellationToken);
}
