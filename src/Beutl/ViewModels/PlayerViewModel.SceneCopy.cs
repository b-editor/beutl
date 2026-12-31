using Beutl.Audio.Composing;
using Beutl.Editor.Models;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public partial class PlayerViewModel
{
    // What has the preview for itself. PlayPause and Exit are what the user asks for, Interrupted that something else is about to
    // play.
    internal sealed record Review(Action PlayPause, Action Interrupted, Action Exit);

    private Review? _review;
    private volatile SceneCopyPreview? _sceneCopy;

    // Whether the preview shows copies of the scene. Nothing in it can be picked or changed then.
    internal ReactivePropertySlim<bool> IsReviewing { get; } = new();

    internal void BeginReview(Review review)
    {
        CancelRendering();
        EndEffectComparison();
        StopPuppetPinPlacement();
        FinishMatteTools();
        _review = review;
        IsReviewing.Value = true;
    }

    internal void EndReview()
    {
        _review = null;
        IsReviewing.Value = false;
    }

    // As Pause, and what is still on its way to the preview no longer gets there, nor moves the playhead.
    internal Task StopPlaybackAsync()
    {
        _sessionGuard.Disown();
        return Pause();
    }

    internal SceneCopyPreview? SceneCopy => _sceneCopy;

    internal SceneRenderer ShownRenderer => _sceneCopy?.Renderer ?? EditViewModel.Renderer.Value;

    internal FrameCacheManager ShownFrameCache => _sceneCopy?.FrameCache ?? EditViewModel.FrameCacheManager.Value;

    // Of the same scene, also while the UI thread puts another one on the preview.
    internal (SceneRenderer Renderer, FrameCacheManager FrameCache) GetShown()
        => _sceneCopy is { } copy ? (copy.Renderer, copy.FrameCache) : (EditViewModel.Renderer.Value, EditViewModel.FrameCacheManager.Value);

    private SceneComposer ShownComposer => _sceneCopy?.Composer ?? EditViewModel.Composer.Value;

    // Takes effect at once, so it is for when nothing plays. Null is the scene itself. The copy stays with the caller.
    internal void ShowSceneCopy(SceneCopyPreview? copy)
    {
        if (ReferenceEquals(_sceneCopy, copy)) return;

        _sceneCopy = copy;
        if (copy is not null) ApplyMaxFrameSizeToCacheOptions(copy.FrameCache);
        QueueRender();
    }

    // Plays these parts one after the other without a pause between them, from the playhead, which is in the first of them. shown
    // tells on the UI thread which part a frame is from. False when it was stopped before the end.
    internal async Task<bool> PlayPartsAsync(IReadOnlyList<TimeRange> parts, Action<int> shown)
    {
        var part = new PartPlayback(parts[0].End, parts, shown);
        Play(part);
        if (_part != part) return false;

        await _playing.Where(static playing => !playing).Take(1).DefaultIfEmpty();
        return part.IsPlayed;
    }

    // Around all objects of an element that are drawn. One alone keeps its own shape.
    internal static Point[]? FindCorners(SceneRenderer renderer, Drawable[] drawables, Size frame)
    {
        Point[][] drawn = [.. drawables.Select(drawable => FindCorners(renderer, drawable, frame)).OfType<Point[]>()];
        if (drawn.Length <= 1) return drawn.FirstOrDefault();

        Point[] points = [.. drawn.SelectMany(corners => corners)];
        float left = points.Min(point => point.X), top = points.Min(point => point.Y);
        float right = points.Max(point => point.X), bottom = points.Max(point => point.Y);
        return [new(left, top), new(right, top), new(right, bottom), new(left, bottom)];
    }

    // Of the box that the handles are around.
    internal static Point[]? FindCorners(SceneRenderer renderer, Drawable drawable, Size frame)
        => MeasureDrawn(renderer, drawable, frame) is var (_, box, matrix)
            ? [.. new[] { box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft }.Select(matrix.Transform)]
            : null;

    // The center is that of the layout, which is where an object without a position of its own is. What a text draws is not in the
    // middle of it. A group has no layout, and is where what it holds is drawn.
    internal static (Point Center, Rect Box, Matrix Matrix)? MeasureDrawn(SceneRenderer renderer, Drawable drawable, Size frame)
    {
        if (renderer.TryGetRenderedDrawableResource(drawable) is not { } resource) return null;

        Rect? drawn = renderer.GetBoundary(drawable);
        return MeasureOverlayGeometry(renderer, drawable, resource, drawn, frame, allowLayoutFallback: false) is var (box, matrix, _)
            ? (matrix.Transform(new Rect(resource.Measure(frame)).Center), box, matrix)
            : drawn is { Width: > 0, Height: > 0 } bounds ? (bounds.Center, bounds, Matrix.Identity) : null;
    }
}
