using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Sessions;

public interface ILiveSessionBinding
{
    Scene? ActiveScene { get; }

    HistoryManager? ActiveHistory { get; }

    bool IsAlive { get; }

    void Invoke(Action action);

    // Runs action once the editor has no edit session open, waiting at most sessionWait for it to end.
    void InvokeEdit(Action action, TimeSpan sessionWait, CancellationToken cancellationToken) => Invoke(action);

    /// <summary>
    /// Executes one synchronous history batch through the live editor's playback guard.
    /// </summary>
    /// <remarks>
    /// Implementations must serialize with editor history commands, evaluate
    /// <paramref name="shouldPause"/> before flushing pending mutations, pause and drain active
    /// playback when needed, flush pending mutations, and run <paramref name="operation"/> on the
    /// editor thread before releasing the shared guard.
    /// </remarks>
    ValueTask<TResult> ExecuteHistoryMutationAsync<TResult>(
        Func<HistoryManager, bool> shouldPause,
        Func<HistoryManager, TResult> operation,
        CancellationToken cancellationToken = default,
        TimeSpan? sessionWait = null);
}

internal interface ILiveElementBinding
{
    IReadOnlyList<Element> GetSelectedElements();

    ValueTask<ElementAddResult> AddElementsAsync(
        Scene scene, IReadOnlyList<ElementDescription> descriptions,
        Func<Scene, Action?> captureValidation, CancellationToken cancellationToken);
}

// Live editor view state that has no file-session counterpart: the playhead, playback, the object
// selected in the property tabs, and the timeline zoom and visible range.
internal interface ILiveEditorContextBinding
{
    LiveEditorContextSnapshot GetEditorContext();
}

internal sealed record LiveEditorContextSnapshot(
    MediaTime? Playhead,
    bool? IsPlaying,
    Guid? SelectedObjectId,
    double? TimelineScale,
    double? VisibleStartSeconds,
    double? VisibleEndSeconds);

internal interface ILiveMediaRepairBinding
{
    MissingMediaService MissingMediaDetector { get; }

    IReadOnlyList<MediaReference> MediaReferencesForRepair { get; }

    ValueTask<(MediaRepairSelection[] Applied, IReadOnlyList<MissingMedia> Remaining)> ApplyMediaRepairsAsync(
        Scene scene, IReadOnlyList<MediaRepairSelection> selections, TimeSpan editWait, CancellationToken cancellationToken);
}

// An editor that tells the changes other writers make to its scene's files from its own reads of them.
internal interface ILiveDiskReadBinding
{
    // The open copy has just read the scene's files again, in a read that began at readSince, so it holds what they held.
    void ReadFromDisk(DateTime readSince);
}
