using Avalonia.Input;
using Beutl.Controls;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using AvaPoint = Avalonia.Point;

namespace Beutl.Views;

public partial class PlayerView
{
    // Where the object stops when it is dragged from its place in the frame. Null when it is not in the frame, or when the render
    // thread does not answer in time.
    private PlacementSnap? FindSnap(EditViewModel editor, Drawable dragged, MediaTime time)
    {
        Scene scene = editor.Scene;
        Drawable[] others = [.. scene.Children
            .Where(element => element.IsEnabled.Value && element.Range.Contains(time))
            .SelectMany(element => element.Objects.OfType<Drawable>())
            .Where(drawable => !ReferenceEquals(drawable, dragged))];
        Size frame = scene.FrameSize.Value.ToSize(1);
        return QueryRenderThread(
            () =>
            {
                SceneRenderer renderer = editor.Renderer.Value;
                if (renderer.IsDisposed || FindPlace(renderer, dragged, frame) is not { } own) return null;

                Point[] centers = [.. others.Select(other => FindPlace(renderer, other, frame)?.Center).OfType<Point>()];
                return new PlacementSnap(own.Center, own.Box, frame, centers);
            },
            null);
    }

    private static (Point Center, Rect Box)? FindPlace(SceneRenderer renderer, Drawable drawable, Size frame)
        => MeasureDrawn(renderer, drawable, frame) is var (center, box, matrix) ? (center, box.TransformToAABB(matrix)) : null;

    // Of the box that the handles are around.
    private static Point[]? FindCorners(SceneRenderer renderer, Drawable drawable, Size frame)
        => MeasureDrawn(renderer, drawable, frame) is var (_, box, matrix)
            ? [.. new[] { box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft }.Select(matrix.Transform)]
            : null;

    // The center is that of the layout, which is where an object without a position of its own is. What a text draws is not in the
    // middle of it. A group has no layout, and is where what it holds is drawn.
    private static (Point Center, Rect Box, Matrix Matrix)? MeasureDrawn(SceneRenderer renderer, Drawable drawable, Size frame)
    {
        if (renderer.TryGetRenderedDrawableResource(drawable) is not { } resource) return null;

        Rect? drawn = renderer.GetBoundary(drawable);
        return PlayerViewModel.MeasureOverlayGeometry(renderer, drawable, resource, drawn, frame, allowLayoutFallback: false) is var (box, matrix, _)
            ? (matrix.Transform(new Rect(resource.Measure(frame)).Center), box, matrix)
            : drawn is { Width: > 0, Height: > 0 } bounds ? (bounds.Center, bounds, Matrix.Identity) : null;
    }

    private sealed partial class MouseControlTransformHandles
    {
        // On the screen, at any zoom.
        private const double MoveThreshold = 4;
        private const double SnapDistance = 7;

        // A corner drag that keeps the aspect ratio stops here in place of turning the object over.
        private const double SmallestCornerRatio = 0.01;

        private PlacementSnap? _snap;
        private (float? X, float? Y) _snapped;
        private bool _isMoving;

        // How many pixels of the screen one of the preview image is.
        private double Zoom => ViewModel.FrameMatrix.Value.M11;

        // A click, or the first of a double click, does not shift what it selects when the pointer is not held quite still.
        private bool IsMoveStarted(PressState press, AvaPoint current)
            => _isMoving |= Kind is not (TransformHandlesOverlay.HandleKind.None or TransformHandlesOverlay.HandleKind.Center)
                || AvaPoint.Distance(press.StartImagePos, current) * Zoom >= MoveThreshold;

        // With the Command or the Ctrl key the object goes where the pointer does.
        private PlacementSnapResult Snap(PressState press, Vector movement, PointerEventArgs e)
        {
            PlacementSnapResult result = _snap is null || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0
                ? new PlacementSnapResult(movement, null, null)
                : _snap.Apply(movement, (float)(SnapDistance / (press.Viewport.FrameScale * Zoom)));

            if ((result.X is not null && result.X != _snapped.X) || (result.Y is not null && result.Y != _snapped.Y))
                NativeHapticFeedback.PerformAlignment(View, e.Timestamp);
            _snapped = (result.X, result.Y);
            View.transformHandlesOverlay.ShowSnapLines(result.X * press.Viewport.FrameScale, result.Y * press.Viewport.FrameScale);
            return result;
        }

        // Puts the center of the object into the middle of the frame, as a drag to there does.
        public void MoveToMiddle(Drawable drawable, Element element)
        {
            if (View.ViewportTransform is not { } viewport || View.RefusesEdit(element)) return;

            SceneRenderer renderer = EditViewModel.Renderer.Value;
            _press = ReferenceEquals(View.transformHandlesOverlay.Drawable, drawable)
                ? CreatePressOnHandles(View.transformHandlesOverlay.PivotImage)
                : CreatePressOnBody(drawable, element, viewport, default,
                    QueryRenderThread(() => renderer.IsDisposed ? null : renderer.GetLocalBoundary(drawable)?.Transform, null));
            EnsureOnFirstMove();
            if (_press is { } press && _ensured is { } ensured && _snap is { } snap)
            {
                MoveBy(press, ensured, snap.ToMiddle);
                _changed = true;
                InvalidateFrameCache();
            }

            EndInteraction();
        }

        private void EndSnap()
        {
            _snap = null;
            _snapped = default;
            _isMoving = false;
            View.transformHandlesOverlay.ShowSnapLines(null, null);
        }
    }
}
