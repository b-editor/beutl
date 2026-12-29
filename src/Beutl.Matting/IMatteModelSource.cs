using Beutl.Media.Mattes;
using Beutl.RuntimeComponents;

namespace Beutl.Matting;

// How what a model needs to be downloaded first stands.
internal enum MatteModelDownloadState
{
    Ready,
    // Not there, and nothing is on its way: it has not been asked for, or the user canceled it.
    Missing,
    Downloading,
    Failed,
}

internal readonly record struct MatteModelDownload(
    MatteModelDownloadState State, long BytesDone = 0, long BytesTotal = 0, RuntimeComponentFailure? Failure = null)
{
    public static MatteModelDownload Ready { get; } = new(MatteModelDownloadState.Ready);
}

// The models that this computer can run.
internal interface IMatteModelSource : IDisposable
{
    // The model that finds the subjects here, or null where there is none.
    string? GetName(BackgroundRemovalAccuracy accuracy);

    // Starts what has to be downloaded first, and gives null meanwhile.
    IMatteModel? TryGet(string name);

    // Waits for the download. Throws BackgroundMatteException where the model cannot be had.
    IMatteModel Get(string name, CancellationToken cancellationToken);

    // Whether this computer can follow picked subjects.
    bool HasTracker => false;

    // Starts what has to be downloaded first, and gives null meanwhile.
    ITrackerModel? TryGetTracker() => null;

    ITrackerModel GetTracker(CancellationToken cancellationToken)
        => throw new BackgroundMatteException("This computer cannot follow picked subjects.");

    // Raised on any thread when a download starts, goes on, ends or fails.
    event Action? DownloadChanged
    {
        add { }
        remove { }
    }

    MatteModelDownload GetDownload(string name) => MatteModelDownload.Ready;

    // Starts the download unless the model is there. The user's asking also tries again what failed or was canceled.
    MatteModelDownload Download(string name, bool isAskedFor) => MatteModelDownload.Ready;

    void CancelDownload(string name)
    {
    }
}
