using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.RuntimeComponents;

namespace Beutl.Matting;

/// <summary>Where the analysis of a video or an image stands.</summary>
public enum BackgroundMatteAnalysisState
{
    /// <summary>Another analysis comes first.</summary>
    Waiting,

    /// <summary>The model is downloaded and installed.</summary>
    Installing,

    Running,

    /// <summary>The user stopped it. What was made is kept.</summary>
    Stopped,

    /// <summary>It cannot go on, and <see cref="BackgroundMatteAnalysisStatus.Failure"/> says why. Nothing starts it again by itself.</summary>
    Failed,

    /// <summary>Every wanted frame has its matte.</summary>
    Done,
}

/// <summary>Why an analysis cannot go on.</summary>
/// <param name="Download">What failed where the model could not be downloaded, and <see langword="null"/> where looking did.</param>
/// <param name="Message">What happened, for the log and for agents.</param>
public sealed record BackgroundMatteFailure(RuntimeComponentFailure? Download, string Message);

/// <summary>What an analysis is like now.</summary>
/// <param name="State">What it is doing.</param>
/// <param name="WantedFrames">The frames that are wanted.</param>
/// <param name="Missing">The wanted frames that have no matte yet.</param>
/// <param name="Remaining">How long the missing ones take, or <see langword="null"/> before that can be told.</param>
/// <param name="DownloadedBytes">What has arrived of the model, while it is installed.</param>
/// <param name="DownloadSize">The size of that download, or <see langword="null"/> while nothing is installed.</param>
/// <param name="Failure">Why it failed.</param>
/// <param name="FoundNoSubject">
/// Every wanted frame has its matte, and none of them keeps anything. The pictures are then drawn as they are.
/// </param>
public sealed record BackgroundMatteAnalysisStatus(
    BackgroundMatteAnalysisState State,
    int WantedFrames,
    MatteFrameSet Missing,
    TimeSpan? Remaining = null,
    long DownloadedBytes = 0,
    long? DownloadSize = null,
    BackgroundMatteFailure? Failure = null,
    bool FoundNoSubject = false)
{
    /// <summary>The wanted frames that have their matte.</summary>
    public int MadeFrames => WantedFrames - Missing.Count;

    /// <summary>
    /// The wanted frames on which a picked subject is not, as far as they have been followed, as when it has left the picture or
    /// something covers it. Its place is transparent there.
    /// </summary>
    public MatteFrameSet HiddenFrames { get; init; } = MatteFrameSet.Empty;

    /// <summary>
    /// Those of <see cref="Missing"/> that have their matte, but not yet all that was painted over it on the frames around.
    /// </summary>
    public MatteFrameSet Uncorrected { get; init; } = MatteFrameSet.Empty;
}

/// <summary>How much a render would have to analyse first.</summary>
/// <param name="MissingFrames">The wanted frames that have no matte.</param>
/// <param name="Time">How long they take, or <see langword="null"/> before that can be told.</param>
public readonly record struct BackgroundMatteEstimate(int MissingFrames, TimeSpan? Time);

/// <summary>
/// Makes the mattes that a project needs ahead of the preview. It works through one analysis at a time, from the frame at the playhead on.
/// </summary>
public interface IBackgroundMatteAnalyzer
{
    /// <summary>Raised on any thread when something about an analysis changed, at most about ten times a second.</summary>
    event EventHandler? AnalysesChanged;

    /// <summary>
    /// Whether the accuracy chooses between two models here: the model of the operating system and the one that Beutl downloads.
    /// </summary>
    bool HasAccuracyChoice { get; }

    // Whether this computer can follow picked subjects. There is no ONNX Runtime for a Mac with an Intel processor.
    bool CanPickSubjects { get; }

    // Where the download that picking needs stands, or null where none is on its way or has failed. AnalysesChanged tells of changes.
    BackgroundMattePickerDownload? PickerDownload { get; }

    // Looks at a picture, a frame of a video or an image as it is decoded, so that the clicks on it are answered quickly. Asking for it
    // starts the download of the model that follows subjects, also again after it failed.
    ISubjectPicker OpenPicker(Bitmap picture);

    // The masks of the picked subjects on a frame, as far as they have been followed to it. It reads the tracks from their files.
    IReadOnlyList<BackgroundMattePickedSubject> FindPickedSubjects(BackgroundMatteSubject subject, int frame);

    void CancelPickerDownload();

    // The matte of a frame as the preview would draw it now, with what was painted over it as far as that has been followed to it, or null
    // while there is none.
    BackgroundMatte? FindMatte(BackgroundMatteSubject subject, int frame, bool reducesFlicker);

    /// <summary>Gets the analysis of a file for a new owner, who then says which of its frames are wanted.</summary>
    IBackgroundMatteAnalysis Open(BackgroundMatteSubject subject);

    /// <summary>Tells how much of <paramref name="wanted"/> still has to be analysed.</summary>
    Task<BackgroundMatteEstimate> EstimateAsync(IReadOnlyList<BackgroundMatteWanted> wanted, CancellationToken cancellationToken);
}

/// <summary>One owner's view of the analysis of a file. Owners of the same file share the analysis.</summary>
/// <remarks>Disposing it takes back what the owner wants. An analysis without an owner stops, and its mattes stay.</remarks>
public interface IBackgroundMatteAnalysis : IDisposable
{
    BackgroundMatteSubject Subject { get; }

    BackgroundMatteAnalysisStatus Status { get; }

    /// <summary>Takes the place of the frames that this owner wants.</summary>
    void Want(MatteFrameSet frames);

    /// <summary>Says which frame of the file the preview shows, so that the analysis goes on from there.</summary>
    void SetPlayhead(int? frame);

    /// <summary>Stops the analysis, for every owner, until <see cref="Resume"/>.</summary>
    void Stop();

    /// <summary>Goes on after <see cref="Stop"/>.</summary>
    void Resume();

    /// <summary>Tries again after a failure.</summary>
    void Retry();
}

// The download of the model that follows subjects, while it is fetched or after it failed.
public sealed record BackgroundMattePickerDownload(long DownloadedBytes, long? DownloadSize, RuntimeComponentFailure? Failure);

// One picked subject on a frame, as a matte like those of ISubjectPicker, or null where it is not on the frame.
public sealed record BackgroundMattePickedSubject(int Subject, BackgroundMatte? Matte);

// The subjects that clicks pick on one picture.
public interface ISubjectPicker : IDisposable
{
    // The subject that the clicks pick, applied in their order, as a matte of 256 x 256 over the whole picture whose values are how
    // sure the model is, or null where they pick nothing. The frame and the subject of the clicks do not matter here. A later call
    // answers for an earlier one that is still waiting, which is canceled.
    Task<BackgroundMatte?> SelectAsync(IReadOnlyList<BackgroundRemovalPick> clicks, CancellationToken cancellationToken);
}
