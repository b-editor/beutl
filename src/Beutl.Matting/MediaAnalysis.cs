using Beutl.RuntimeComponents;

namespace Beutl.Matting;

/// <summary>Where the analysis of a video or an image stands.</summary>
public enum MediaAnalysisState
{
    /// <summary>Another analysis comes first.</summary>
    Waiting,

    /// <summary>The model is downloaded and installed.</summary>
    Installing,

    Running,

    /// <summary>The user stopped it. What was made is kept.</summary>
    Stopped,

    /// <summary>It cannot go on, and its failure says why. Nothing starts it again by itself.</summary>
    Failed,

    /// <summary>Everything that is wanted has been made.</summary>
    Done,
}

/// <summary>Why an analysis cannot go on.</summary>
/// <param name="Download">What failed where the model could not be downloaded, and <see langword="null"/> where looking did.</param>
/// <param name="Message">What happened, for the log and for agents.</param>
public sealed record MediaAnalysisFailure(RuntimeComponentFailure? Download, string Message);
