using Beutl.JsonConverters;
using Beutl.Language;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed class SceneTimeRangeService : ISceneTimeRangeService
{
    private readonly HistoryManager _historyManager;

    public SceneTimeRangeService(HistoryManager historyManager)
    {
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
    }

    public void SetStart(Scene scene, MediaTime newStart)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ApplyStart(scene, newStart);
        _historyManager.Commit(CommandNames.ChangeSceneStart);
    }

    public void SetEnd(Scene scene, MediaTime newEnd)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ApplyEnd(scene, newEnd);
        _historyManager.Commit(CommandNames.ChangeSceneDuration);
    }

    public void UpdateStartDrag(Scene scene, MediaTime pointerTime, MediaTime initialStart, MediaTime initialDuration)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ApplyStartDrag(scene, pointerTime, initialStart, initialDuration);
    }

    public void UpdateEndDrag(Scene scene, MediaTime pointerTime)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ApplyEndDrag(scene, pointerTime);
    }

    internal static MediaTime GetFrameDuration(Scene scene) => MediaTime.FromFrames(1, scene.GetFrameRate());

    // A time within a tick of a frame, as one written by hand can be, as that frame; other times are kept.
    internal static MediaTime SnapToFrame(Scene scene, MediaTime time) =>
        MediaTimeJsonConverter.SnapToFrame(time, scene.GetFrameRate());

    // The frame of the scene nearest time, where the preview and an export take it to be.
    private static MediaTime NearestFrame(Scene scene, MediaTime time) =>
        time.RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);

    // The last start that keeps a frame before end, or zero when there is none.
    private static MediaTime LastStart(Scene scene, MediaTime end)
    {
        Rational rate = scene.GetFrameRate();
        long frame = end.ToFrame(rate, MidpointRounding.AwayFromZero) - 1;
        return MediaTime.FromFrames(Math.Max(0, frame), rate);
    }

    /// <summary>
    /// One-shot start update (keyboard / menu path). The start goes to the nearest
    /// frame. Setting start past the current end shifts the end forward one frame
    /// and snaps start to the old end.
    /// </summary>
    private static void ApplyStart(Scene scene, MediaTime newStart)
    {
        MediaTime frame = GetFrameDuration(scene);
        MediaTime sceneEnd = scene.FromWindowTime(scene.Duration.Value);
        MediaTime gridEnd = NearestFrame(scene, sceneEnd);
        newStart = NearestFrame(scene, newStart);

        if (newStart > gridEnd)
        {
            // Start past end: the end goes one frame past the new start, and the start to the old end.
            scene.Duration.Value = newStart + frame - gridEnd;
            scene.Start.Value = gridEnd;
            return;
        }

        MediaTime lastStart = LastStart(scene, gridEnd);
        if (newStart > lastStart)
            newStart = lastStart;
        if (newStart < MediaTime.Zero)
            newStart = MediaTime.Zero;

        MediaTime newDuration = sceneEnd - newStart > frame ? sceneEnd - newStart : frame;
        scene.Duration.Value = newDuration;
        scene.Start.Value = newStart;
    }

    /// <summary>
    /// One-shot end update (keyboard / menu path). An end before the current
    /// start shifts both start and duration backward.
    /// </summary>
    private static void ApplyEnd(Scene scene, MediaTime newEnd)
    {
        MediaTime frame = GetFrameDuration(scene);

        if (newEnd < scene.Start.Value)
        {
            // End dragged before the start: shift both back one frame, the start onto a frame.
            MediaTime shifted = NearestFrame(scene, newEnd - frame);
            if (shifted < MediaTime.Zero)
                shifted = MediaTime.Zero;
            scene.Duration.Value = scene.Start.Value - shifted;
            scene.Start.Value = shifted;
            return;
        }

        MediaTime duration = scene.ToWindowTime(newEnd);
        if (duration <= MediaTime.Zero)
            duration = frame;
        scene.Duration.Value = duration;
    }

    /// <summary>
    /// Drag-phase start update. Clamps start to <c>[0, initialEnd - 1 frame]</c>,
    /// with the end taken to the nearest frame, against the end captured at
    /// drag-press, pinning the scene end. Unlike <see cref="ApplyStart"/> it never
    /// shifts the end forward (drag past end clamps to the end).
    /// </summary>
    private static void ApplyStartDrag(
        Scene scene,
        MediaTime newStart,
        MediaTime initialStart,
        MediaTime initialDuration
    )
    {
        MediaTime sceneEnd = initialStart + initialDuration;
        MediaTime lastStart = LastStart(scene, sceneEnd);

        // The pointer is on a frame (the views round it), and so is the last start.
        if (newStart > lastStart)
            newStart = lastStart;
        if (newStart < MediaTime.Zero)
            newStart = MediaTime.Zero;

        scene.Start.Value = newStart;
        scene.Duration.Value = sceneEnd - newStart;
    }

    /// <summary>
    /// Drag-phase end update. Clamps duration to <c>>= 1 frame</c> and never
    /// touches <see cref="Scene.Start"/>; dragging left of Start must only
    /// shrink duration, not move the scene backward.
    /// </summary>
    private static void ApplyEndDrag(Scene scene, MediaTime pointerTime)
    {
        MediaTime frame = GetFrameDuration(scene);

        MediaTime duration = scene.ToWindowTime(pointerTime);
        if (duration < frame)
            duration = frame;
        scene.Duration.Value = duration;
    }
}
