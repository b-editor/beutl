using Beutl.Matting;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.MediaAnalysis;

// An analysis that an open scene wants and that runs or waits, for what lists it. Subject tells it apart from the others, also from those of
// another scene that shares it. An indeterminate one is over in a moment, so nobody is told how far it is.
internal sealed record MediaAnalysisActivity(
    object Subject, string Title, MediaAnalysisState State, int Made, int Wanted, TimeSpan? Remaining, bool IsIndeterminate = false);

// Keeps the analyses of one kind in step with an open scene.
internal interface IMediaAnalysisSession
{
    // Raised on the UI thread when an analysis, or what the scene wants, changed.
    event EventHandler? Changed;

    IReadOnlyList<MediaAnalysisActivity> GetActivities();

    void Stop(object subject);

    // The parts of element that are analyzed, as fractions of its length, or null while nothing is missing.
    IReadOnlyList<(double Start, double End)>? GetElementProgress(Element element);
}

internal static class MediaAnalysisStates
{
    // What the row above the fields tells first, where something needs several analyses.
    public static int GetUrgency(this MediaAnalysisState state) => state switch
    {
        MediaAnalysisState.Failed => 0,
        MediaAnalysisState.Installing => 1,
        MediaAnalysisState.Running => 2,
        MediaAnalysisState.Waiting => 3,
        MediaAnalysisState.Stopped => 4,
        _ => 5,
    };

    public static bool IsActive(this MediaAnalysisState state)
        => state is MediaAnalysisState.Running or MediaAnalysisState.Waiting or MediaAnalysisState.Installing;
}
