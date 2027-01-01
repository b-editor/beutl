using Avalonia.Input;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using AvaPoint = Avalonia.Point;

namespace Beutl.Views;

// While the window of a gradient is open, the preview has the line of the gradient and its colors in place of the handles that move
// the object.
public partial class PlayerView
{
    // Where the brush lies on the object in the frame that is shown.
    private (Drawable Drawable, bool IsOfStroke, Rect Box, Matrix ToFrame)? _gradientPlace;

    // The point of the circle of a radial gradient that its handle is on, in turns from the right, as only the radius is a property.
    private (Brush? Brush, float Direction) _radialHandle;

    private static readonly Cursor s_addColor = new(StandardCursorType.DragCopy);

    // The cursor for what is edited under the pointer, while it is shown.
    private Cursor? _editCursor;

    // The gradient that nothing in the frame is drawn with, such as the fill of a text whose letters all have a color tag.
    private BrushEditorViewModel? _unseenGradient;

    private void SubscribeGradient(PlayerViewModel viewModel)
    {
        IReadOnlyReactiveProperty<BrushEditorViewModel?> open = viewModel.EditViewModel.GetRequiredService<OpenBrush>().Current;
        open.ObserveOnUIDispatcher().Subscribe(_ => UpdateGradient()).DisposeWith(_disposables);
        open.Select(brush => brush is null ? Observable.Empty<int>() : brush.SelectedStop).Switch()
            .ObserveOnUIDispatcher()
            .Subscribe(_ => ShowGradient())
            .DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            _gradientPlace = null;
            _unseenGradient = null;
            _radialHandle = default;
            gradientOverlay.Show(null);
        }).DisposeWith(_disposables);
    }

    // The gradient whose window is open, on the object with the handles.
    private BrushEditorViewModel? FindOpenGradient()
        => _textEdit is null && DataContext is PlayerViewModel viewModel
            && viewModel.EditViewModel.GetService<OpenBrush>()?.Current.Value is { IsDisposed: false, Value.Value: GradientBrush } brush
            && brush.Painted is Drawable painted && ReferenceEquals(painted, transformHandlesOverlay.Drawable)
                ? brush
                : null;

    // The same while it is seen, and has its line in place of the handles.
    private BrushEditorViewModel? FindGradient() => FindOpenGradient() is { } brush && brush != _unseenGradient ? brush : null;

    private void UpdateHiddenHandles()
    {
        transformHandlesOverlay.HidesHandles = FindGradient() is not null || _textEdit is not null;
        UpdateMotionPath();
        UpdateSelectionBar();
    }

    private void UpdateGradient()
    {
        BrushEditorViewModel? brush = FindOpenGradient();
        UpdateHiddenHandles();
        if (brush is null)
        {
            _gradientPlace = null;
            _unseenGradient = null;
            ShowGradient();
            if (_textEdit is null && _inputTarget is null) ShowEditCursor(null);
            return;
        }

        Drawable drawable = transformHandlesOverlay.Drawable!;
        Matrix matrix = transformHandlesOverlay.UserMatrix;
        int generation = _transformHandleGeneration;
        SceneRenderer renderer = ((PlayerViewModel)DataContext!).EditViewModel.Renderer.Value;
        bool isOfStroke = brush.IsOfStroke;
        _ = UpdateAsync();

        async Task UpdateAsync()
        {
            try
            {
                (Rect Box, Matrix Transform)? found = await RenderThread.Dispatcher.InvokeAsync(
                    () => renderer.IsDisposed ? null : renderer.TryGetRenderedDrawableResource(drawable)?.FindBrushBox(isOfStroke));
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _transformHandleGeneration) return;

                    _gradientPlace = found is { Box: { Width: > 0, Height: > 0 } box, Transform: var transform }
                        ? (drawable, isOfStroke, box, transform * matrix)
                        : null;
                    _unseenGradient = _gradientPlace is null ? brush : null;
                    UpdateHiddenHandles();
                    ShowGradient();
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogError(ex, "Failed to find where the gradient is.");
            }
        }
    }

    // Shows what the brush has now, which can be ahead of the frame while it is dragged.
    private void ShowGradient()
    {
        GradientOverlay.Content? content = null;
        if (_gradientPlace is { } place && FindGradient() is { } brush && place.IsOfStroke == brush.IsOfStroke
            && ReferenceEquals(place.Drawable, transformHandlesOverlay.Drawable)
            && transformHandlesOverlay.Viewport is { } viewport
            && brush.ReadPlacement(place.Box, FindDirection(brush)) is { } placement)
        {
            Matrix toImage = brush.ReadBrushTransform(place.Box) * place.ToFrame
                * Matrix.CreateScale((float)viewport.FrameScale, (float)viewport.FrameScale);
            GradientShape shape = brush.Value.Value switch
            {
                RadialGradientBrush => GradientShape.Radial,
                ConicGradientBrush => GradientShape.Conic,
                _ => GradientShape.Linear,
            };
            content = new GradientOverlay.Content(shape, placement, place.Box, toImage, brush.ReadStops(), brush.SelectedStop.Value);
        }

        gradientOverlay.Show(content);
    }

    private float FindDirection(BrushEditorViewModel brush)
        => ReferenceEquals(_radialHandle.Brush, brush.Value.Value) ? _radialHandle.Direction : 0;

    private void RemoveSelectedColor(PlayerViewModel viewModel, BrushEditorViewModel brush)
    {
        if (RefusesEdit(transformHandlesOverlay.Element)) return;

        viewModel.EditViewModel.HistoryManager.ExecuteInTransaction(brush.RemoveSelectedStop, brush.EditName, EditNames.Expression);
        brush.EndPreview(confirmed: true);
        ShowGradient();
    }

    // Says what a press would do.
    private void ShowGradientCursor(PointerEventArgs e)
    {
        ShowEditCursor(DataContext is not PlayerViewModel { IsMoveMode.Value: true } ? null : gradientOverlay.HitTest(e.GetPosition(image)) switch
        {
            (GradientHandle.Line, _) => s_addColor,
            not null => Cursors.Hand,
            null => null,
        });
    }

    // Null when nothing that is edited is under the pointer. A tool that was chosen meanwhile has set its own cursor, which stays.
    private void ShowEditCursor(Cursor? cursor)
    {
        if (cursor == _editCursor) return;

        if (cursor is not null || framePanel.Cursor == _editCursor) framePanel.Cursor = cursor;
        _editCursor = cursor;
    }

    private MouseControlGradient? CreateGradientHandler(PlayerViewModel viewModel, AvaPoint point)
        => gradientOverlay is { Shown: { } shown } && FindGradient() is { } brush && gradientOverlay.HitTest(point) is var (handle, stop)
            ? new MouseControlGradient(this, viewModel, brush, shown, handle, stop)
            : null;

    private sealed class MouseControlGradient(
        PlayerView view, PlayerViewModel model, BrushEditorViewModel brush, GradientOverlay.Content start, GradientHandle handle, int stop)
        : IEditingInteraction
    {
        private const double MoveThreshold = 3;

        // How far from the line, in pixels of the screen, a color goes when it is released there.
        private const double LeaveDistance = 64;

        // In radians.
        private const float StraightenTolerance = 0.05f;

        private IPointer? _pointer;
        private AvaPoint _press;
        private AvaPoint _grabbed;
        private Matrix _toBrush;
        private DragSession? _drag;
        private bool _isStraight;

        public bool IsDragging => _drag is not null;

        private GradientOverlay Overlay => view.gradientOverlay;

        private bool MovesStop => handle is GradientHandle.Stop or GradientHandle.Line;

        public void OnPressed(PointerPressedEventArgs e)
        {
            if (model.IsPlaybackActive || !start.ToImage.TryInvert(out _toBrush)) return;

            e.Handled = true;
            _press = e.GetPosition(view.image);
            if (handle == GradientHandle.Stop) brush.SelectedStop.Value = stop;
            if (handle == GradientHandle.Line)
            {
                if (view.RefusesEdit(view.transformHandlesOverlay.Element) || !Begin()) return;

                using (_drag!.Enter())
                    brush.AddStop(RoundOffset(GradientOverlay.FindOffset(start, ToBrush(_press))));
                view.ShowGradient();
            }

            _grabbed = handle switch
            {
                GradientHandle.From => start.From,
                GradientHandle.To => Overlay.GetEnd(start),
                GradientHandle.Stop => Overlay.GetGrip(start, start.Stops[stop].Offset),
                _ => _press,
            };
            _pointer = e.Pointer;
            _pointer.Capture(view.framePanel);
        }

        public void OnMoved(PointerEventArgs e)
        {
            if (_pointer is null) return;
            if (model.IsPlaybackActive)
            {
                EndInteraction();
                return;
            }

            e.Handled = true;
            AvaPoint pointer = e.GetPosition(view.image);
            if (_drag is null)
            {
                if (AvaPoint.Distance(pointer, _press) * Overlay.Zoom < MoveThreshold || view.RefusesEdit(view.transformHandlesOverlay.Element)) return;
                if (!Begin())
                {
                    Reset();
                    return;
                }
            }

            Point point = ToBrush(_grabbed + (pointer - _press));
            using (_drag!.Enter())
            {
                if (MovesStop) MoveStop(point, pointer);
                else MoveEnd(point, e);
            }

            view.ShowGradient();
        }

        public void OnReleased(PointerReleasedEventArgs e)
        {
            if (_pointer is not null) e.Handled = true;
            if (Overlay.IsStopLeaving && _drag is { } drag)
            {
                using (drag.Enter())
                    brush.RemoveSelectedStop();
            }

            EndInteraction();
        }

        public void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => EndInteraction();

        public void EndInteraction()
        {
            if (_drag is { } drag) drag.Confirm();
            else Reset();
        }

        private bool Begin()
        {
            _drag = DragSession.Begin(
                model.EditViewModel, view.framePanel, brush.EditName, Reset, Reset, EditNames.Expression);
            _drag?.EndPreview = brush.EndPreview;
            return _drag is not null;
        }

        private void MoveStop(Point point, AvaPoint pointer)
        {
            Overlay.IsStopLeaving = brush.ReadStops().Count > 2 && Overlay.MeasureDistance(start, pointer) > LeaveDistance;
            brush.MoveStop(RoundOffset(GradientOverlay.FindOffset(start, point)));
        }

        private void MoveEnd(Point point, PointerEventArgs e)
        {
            Rect box = start.Box;
            // The circle of a radial gradient is the same in every direction, and the middle of a circle has none.
            bool turns = start.Shape == GradientShape.Linear || (start.Shape == GradientShape.Conic && handle == GradientHandle.To);
            bool isStraight = false;
            if (turns && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0)
            {
                bool steps = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                Point other = handle == GradientHandle.From ? start.Placement.To : start.Placement.From;
                if (GradientLine.Straighten(other, point, steps ? MathF.PI : StraightenTolerance) is { } straight)
                {
                    point = straight;
                    isStraight = true;
                }
            }

            if (isStraight && !_isStraight) NativeHapticFeedback.PerformAlignment(view, e.Timestamp);
            _isStraight = isStraight;
            if (handle == GradientHandle.From)
            {
                brush.MoveGradientStart(box, point);
                return;
            }

            brush.MoveGradientEnd(box, point);
            if (start.Shape == GradientShape.Radial)
                view._radialHandle = (brush.Value.Value, GradientLine.TurnsOf(point - start.Placement.Center));
        }

        private Point ToBrush(AvaPoint point) => _toBrush.Transform(new Point((float)point.X, (float)point.Y));

        private static float RoundOffset(double offset) => (float)Math.Round(offset, 3);

        private void Reset()
        {
            IPointer? pointer = _pointer;
            _pointer = null;
            _drag = null;
            Overlay.IsStopLeaving = false;
            if (pointer is not null && ReferenceEquals(pointer.Captured, view.framePanel)) pointer.Capture(null);
            view.ShowGradient();
        }
    }
}
