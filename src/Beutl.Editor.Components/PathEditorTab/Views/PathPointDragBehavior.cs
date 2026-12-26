using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Xaml.Interactivity;
using Beutl.Animation;
using Beutl.Api.Services;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.Services;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using BtlPoint = Beutl.Graphics.Point;
using BtlVector = Beutl.Graphics.Vector;

namespace Beutl.Editor.Components.PathEditorTab.Views;

public sealed partial class PathPointDragBehavior : Behavior<Thumb>
{
    private PathPointDragState? _dragState;
    private PathPointDragState[]? _coordDragStates;
    private Point? _lastPoint;
    private Point _startThumbPosition;
    private bool _toggleOnClick;
    private bool _collapseOnClick;
    private Control? _gestureHost;
    private IPointer? _gesturePointer;

    static PathPointDragBehavior()
    {
        IsSelectedProperty.Changed.Subscribe(e =>
            (e.Sender as Thumb)?.Classes.Set("selected", e.NewValue.GetValueOrDefault())
        );
    }

    [GeneratedAttachedProperty]
    public static partial bool GetIsSelected(Thumb owner);

    protected override void OnAttached()
    {
        base.OnAttached();
        if (AssociatedObject is { })
        {
            AssociatedObject.AddHandler(
                InputElement.PointerPressedEvent,
                OnThumbPointerPressed,
                handledEventsToo: true
            );
            AssociatedObject.AddHandler(
                InputElement.PointerReleasedEvent,
                OnThumbPointerReleased,
                handledEventsToo: true
            );
            AssociatedObject.AddHandler(InputElement.PointerMovedEvent, OnThumbPointerMoved, handledEventsToo: true);
            AssociatedObject.AddHandler(
                InputElement.PointerCaptureLostEvent,
                OnThumbPointerCaptureLost,
                handledEventsToo: true
            );
        }
    }

    protected override void OnDetaching()
    {
        base.OnDetaching();
        if (AssociatedObject is { })
        {
            AssociatedObject.RemoveHandler(InputElement.PointerPressedEvent, OnThumbPointerPressed);
            AssociatedObject.RemoveHandler(InputElement.PointerReleasedEvent, OnThumbPointerReleased);
            AssociatedObject.RemoveHandler(InputElement.PointerMovedEvent, OnThumbPointerMoved);
            AssociatedObject.RemoveHandler(InputElement.PointerCaptureLostEvent, OnThumbPointerCaptureLost);
        }
    }

    private void OnReleased()
    {
        _gestureHost?.RemoveHandler(InputElement.KeyDownEvent, OnGestureKeyDown);
        _gestureHost = null;
        _gesturePointer = null;
        IPathEditorView? parent = AssociatedObject?.FindLogicalAncestorOfType<IPathEditorView>();
        if (parent is { DataContext: IPathEditorContext { Element.Value: { } element } viewModel })
        {
            parent.SkipUpdatePosition = false;
            if (_dragState != null)
                viewModel.EditorContext.GetRequiredService<HistoryManager>().Commit(CommandNames.EditPathPoint);
            parent.Refresh();
        }

        _coordDragStates = null;
        _dragState = null;
        _lastPoint = null;
    }

    private void OnThumbPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_lastPoint.HasValue)
        {
            e.Handled = true;

            OnReleased();
        }

        _coordDragStates = null;
        _dragState = null;
        _lastPoint = null;
    }

    private void OnThumbPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (AssociatedObject == null)
            return;

        if (e.InitialPressMouseButton == MouseButton.Right && AssociatedObject is { ContextFlyout: { } flyout })
        {
            flyout.ShowAt(AssociatedObject);
        }

        if (e.InitialPressMouseButton == MouseButton.Left && _lastPoint.HasValue)
        {
            e.Handled = true;

            if (_dragState == null && !AssociatedObject.Classes.Contains("control"))
            {
                if (_toggleOnClick)
                {
                    SetIsSelected(AssociatedObject, false);
                    SynchronizeSelection();
                }
                else if (_collapseOnClick)
                {
                    var parent = AssociatedObject.FindLogicalAncestorOfType<IPathEditorView>();
                    foreach (Thumb item in parent?.GetSelectedAnchors() ?? [])
                        SetIsSelected(item, item == AssociatedObject);
                }
            }

            OnReleased();
        }

        _coordDragStates = null;
        _dragState = null;
        _lastPoint = null;
    }

    private static PathSegment? GetAnchor(
        IPathEditorContext viewModel,
        PathFigure figure,
        PathSegment segment,
        object? tag,
        IEnumerable<PathSegment>? selectedAnchors = null
    )
    {
        if (tag is not string name)
            return null;
        var property = PathEditorHelper.GetControlPointProperties(segment).FirstOrDefault(p => p.Name == name);
        if (property == null)
            return null;
        var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
        var composition = new CompositionContext(clock.CurrentTime.Value);
        bool Connected(PathSegment anchor) =>
            PathPointProperties
                .Get(figure, anchor, composition)
                .Any(p => p.Role != PathPointPropertyRole.Position && ReferenceEquals(p.Property, property));
        if (viewModel.SelectedOperation.Value is { } active && Connected(active))
            return active;
        return (selectedAnchors ?? figure.Segments).FirstOrDefault(Connected);
    }

    private void OnThumbPointerMoved(object? sender, PointerEventArgs e)
    {
        IPathEditorView? parent = AssociatedObject?.FindLogicalAncestorOfType<IPathEditorView>();
        if (
            AssociatedObject is not { DataContext: PathSegment segment }
            || parent
                is not {
                    DataContext: IPathEditorContext
                    {
                        PathFigure.Value: { } figure,
                        Element.Value: { } element
                    } viewModel
                }
            || !_lastPoint.HasValue
        )
        {
            return;
        }

        // Measure from a stable coordinate system; the thumb itself moves during the gesture.
        Point total = e.GetPosition((Control)parent) - _lastPoint.Value;
        if (_dragState == null && Math.Abs(total.X) < 3 && Math.Abs(total.Y) < 3)
            return;
        if (
            (_dragState == null || _coordDragStates == null)
            && !CreateDragState(parent, viewModel, AssociatedObject, figure, segment)
        )
            return;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !AssociatedObject.Classes.Contains("control"))
            total = Math.Abs(total.X) >= Math.Abs(total.Y) ? new Point(total.X, 0) : new Point(0, total.Y);

        var linear = new Matrix(parent.Matrix.M11, parent.Matrix.M12, parent.Matrix.M21, parent.Matrix.M22, 0, 0);
        if (parent.Scale <= 0 || !linear.TryInvert(out Matrix inverse))
            return;
        Point local = inverse.Transform(total / parent.Scale);
        var delta = new BtlVector((float)local.X, (float)local.Y);
        if (
            e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && AssociatedObject.Classes.Contains("control")
            && GetAnchor(viewModel, figure, segment, AssociatedObject.Tag) is { } snapAnchor
        )
        {
            var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
            BtlPoint origin = snapAnchor.GetEndPoint().Evaluate(new CompositionContext(clock.CurrentTime.Value));
            Point initial = parent.Matrix.Invert().Transform(_startThumbPosition / parent.Scale);
            BtlPoint desired = new((float)initial.X + delta.X, (float)initial.Y + delta.Y);
            BtlPoint snapped = PathEditingOperations.SnapAngle(origin, desired);
            delta = new BtlVector(snapped.X - (float)initial.X, snapped.Y - (float)initial.Y);
        }
        _dragState.MoveFromStart(delta);
        UpdatePosition(_dragState);

        void UpdatePosition(PathPointDragState state)
        {
            if (state.Thumb is not { } thumb)
                return;
            var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
            Point point = state.GetInterpolatedValue(clock.CurrentTime.Value).ToAvaPoint();
            PathEditorHelper.SetCanvasPosition(thumb, parent.Matrix.Transform(point) * parent.Scale);
        }

        if (_coordDragStates != null)
        {
            if (AssociatedObject.Classes.Contains("control"))
            {
                if (
                    !e.KeyModifiers.HasFlag(KeyModifiers.Alt) && (viewModel.Symmetry.Value || viewModel.Asymmetry.Value)
                )
                {
                    MirrorOppositeHandles(parent, viewModel, figure, segment, element);
                }
            }
            else
            {
                foreach (PathPointDragState item in _coordDragStates)
                {
                    item.MoveFromStart(delta);
                    UpdatePosition(item);
                }
            }

            viewModel.FigureContext.Value?.InvalidateFrameCache();
        }
    }

    private void MirrorOppositeHandles(
        IPathEditorView parent,
        IPathEditorContext viewModel,
        PathFigure figure,
        PathSegment segment,
        ProjectSystem.Element element
    )
    {
        PathSegment? anchor = GetAnchor(viewModel, figure, segment, AssociatedObject!.Tag);
        if (anchor != null)
        {
            Debug.Assert(_coordDragStates!.Length == 1 || _coordDragStates.Length == 0);

            foreach (PathPointDragState c in _coordDragStates)
            {
                void UpdateThumbPosition(Thumb? thumb, BtlPoint point)
                {
                    if (thumb == null)
                        return;

                    Point p = parent.Matrix.Transform(point.ToAvaPoint());
                    p *= parent.Scale;
                    PathEditorHelper.SetCanvasPosition(thumb, p);
                }

                // アニメーションが有効な時は
                // この区間の開始、終了キーフレームでのアンカーの位置を使う
                if (c.Animation != null)
                {
                    void Set(KeyFrame<BtlPoint>? keyframe)
                    {
                        if (keyframe == null)
                            return;

                        MediaTime keyTime = c.Animation.ToScene(keyframe.KeyTime.Value);

                        var ctx = new CompositionContext(keyTime);
                        keyframe.Value.Value = Mirror(
                            anchor.GetEndPoint().Evaluate(ctx),
                            _dragState!.GetInterpolatedValue(keyTime),
                            keyframe.Value.Value,
                            viewModel.Symmetry.Value
                        );
                    }

                    Set(c.Previous);
                    Set(c.Next);

                    var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
                    UpdateThumbPosition(c.Thumb, c.GetInterpolatedValue(clock.CurrentTime.Value));
                }
                else
                {
                    var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
                    MediaTime time = clock.CurrentTime.Value;
                    BtlPoint newValue = Mirror(
                        anchor.GetEndPoint().Evaluate(new CompositionContext(time)),
                        _dragState!.GetInterpolatedValue(time),
                        c.GetInterpolatedValue(time),
                        viewModel.Symmetry.Value
                    );

                    c.Property.Value = newValue;
                    UpdateThumbPosition(c.Thumb, newValue);
                }
            }
        }
    }

    // The opposite handle on the line from the dragged handle through the anchor, as far from the anchor as the
    // dragged handle when symmetric and as before otherwise. With the dragged handle on the anchor, it lands on the
    // anchor when symmetric and straight below it, at its old length, otherwise.
    internal static BtlPoint Mirror(BtlPoint anchor, BtlPoint dragged, BtlPoint opposite, bool symmetric)
    {
        BtlPoint d = anchor - dragged;
        float distance = MathF.Sqrt((d.X * d.X) + (d.Y * d.Y));
        BtlPoint o = anchor - opposite;
        float length = symmetric ? distance : MathF.Sqrt((o.X * o.X) + (o.Y * o.Y));
        return PathEditorHelper.Round(
            distance == 0 ? new BtlPoint(anchor.X, anchor.Y + length) : anchor + (d * (length / distance))
        );
    }

    private void SetSelectedOperation(IPathEditorView view, IPathEditorContext viewModel, PathSegment segment)
    {
        if (AssociatedObject != null && viewModel.FigureContext.Value is not null)
        {
            if (!AssociatedObject.Classes.Contains("control"))
            {
                viewModel.SelectedOperation.Value = segment;
            }
            else if (
                viewModel.PathFigure.Value is { } figure
                && GetAnchor(
                    viewModel,
                    figure,
                    segment,
                    AssociatedObject.Tag,
                    view.GetSelectedAnchors().Select(t => t.DataContext).OfType<PathSegment>()
                )
                    is { } anchor
            )
            {
                viewModel.SelectedOperation.Value = anchor;
            }
        }
    }

    private void OnThumbPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        IPathEditorView? parent = AssociatedObject?.FindLogicalAncestorOfType<IPathEditorView>();
        if (
            AssociatedObject is not { DataContext: PathSegment segment }
            || parent is not { DataContext: IPathEditorContext { PathFigure.Value: { } figure } viewModel }
        )
        {
            return;
        }

        if (
            !e.GetCurrentPoint(AssociatedObject).Properties.IsLeftButtonPressed
            || !parent.CanDragPoint(AssociatedObject)
        )
            return;
        ((Control)parent).Focus();
        _gestureHost = (Control)parent;
        _gesturePointer = e.Pointer;
        _gestureHost.AddHandler(InputElement.KeyDownEvent, OnGestureKeyDown, RoutingStrategies.Tunnel);
        e.Handled = true;
        parent.SkipUpdatePosition = true;
        _lastPoint = e.GetPosition((Control)parent);
        _startThumbPosition = PathEditorHelper.GetCanvasPosition(AssociatedObject);
        e.Pointer.Capture(AssociatedObject);
        _toggleOnClick = _collapseOnClick = false;
        if (!AssociatedObject.Classes.Contains("control"))
        {
            bool selected = GetIsSelected(AssociatedObject);
            bool extend = (e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Meta)) != 0;
            _toggleOnClick = selected && extend;
            _collapseOnClick = selected && !extend;
            if (!selected && !extend)
                foreach (Thumb item in parent.GetSelectedAnchors())
                    SetIsSelected(item, false);
            SetIsSelected(AssociatedObject, true);
        }
        SetSelectedOperation(parent, viewModel, segment);
    }

    private void OnGestureKeyDown(object? sender, KeyEventArgs e)
    {
        var cancel = AppHelper
            .GetContextCommandManager?.Invoke()
            ?.GetDefinitions<PathEditorTabExtension>()
            .FirstOrDefault(entry => entry.Definition.Id == "pathEditor.cancel");
        if (cancel is null || !ContextCommandManager.Matches(cancel, e))
            return;

        var pointer = _gesturePointer;
        if (_dragState != null && _gestureHost?.DataContext is IPathEditorContext context)
            context.EditorContext.GetRequiredService<HistoryManager>().Rollback();
        _dragState = null;
        OnReleased();
        pointer?.Capture(null);
        e.Handled = true;
    }

    private void SynchronizeSelection()
    {
        if (
            AssociatedObject?.FindLogicalAncestorOfType<IPathEditorView>() is { } parent
            && parent.DataContext is IPathEditorContext context
        )
        {
            context.SelectedOperation.Value = parent.GetSelectedAnchors().LastOrDefault()?.DataContext as PathSegment;
            parent.Refresh();
        }
    }

    [MemberNotNullWhen(true, nameof(_dragState), nameof(_coordDragStates))]
    private bool CreateDragState(
        IPathEditorView view,
        IPathEditorContext viewModel,
        Thumb thumb,
        PathFigure figure,
        PathSegment segment
    )
    {
        IExpressionProperty<BtlPoint>? prop = PathEditorHelper.GetProperty(thumb);
        // A point of a read-only clip stays where it is; the press only selected it.
        if (prop != null && ElementEditability.IsEditable(viewModel.Element.Value))
        {
            HistoryManager history = viewModel.EditorContext.GetRequiredService<HistoryManager>();
            // Commits a pending nudge on its own and stops its timer, so cancellation reverts only this drag.
            history.FlushPendingMutations();
            history.Commit();
            _dragState = CreateThumbDragState(viewModel, segment, prop);
            _dragState.Thumb = thumb;

            if (!thumb.Classes.Contains("control"))
            {
                var list = new List<PathPointDragState>();
                CoordinateControlPoint(list, view, viewModel, figure, segment);
                foreach (Thumb anchor in view.GetSelectedAnchors())
                {
                    if (anchor == thumb)
                        continue;

                    IExpressionProperty<BtlPoint>? prop2 = PathEditorHelper.GetProperty(anchor);
                    if (anchor.DataContext is PathSegment s && prop2 != null)
                    {
                        PathPointDragState d = CreateThumbDragState(viewModel, s, prop2);
                        d.Thumb = anchor;
                        list.Add(d);

                        CoordinateControlPoint(list, view, viewModel, figure, s);
                    }
                }

                _coordDragStates = list.DistinctBy(s => s.Property)
                    .Where(s => !ReferenceEquals(s.Property, prop))
                    .ToArray();
            }
            else
            {
                var list = new List<PathPointDragState>();
                CoordinateAnotherControlPoint(list, view, viewModel, figure, segment, prop);
                _coordDragStates = list.DistinctBy(s => s.Property)
                    .Where(s => !ReferenceEquals(s.Property, prop))
                    .ToArray();
            }

            return true;
        }
        else
        {
            return false;
        }
    }

    internal static void CoordinateControlPoint(
        List<PathPointDragState> list,
        IPathEditorView view,
        IPathEditorContext viewModel,
        PathFigure figure,
        PathSegment segment
    )
    {
        var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
        foreach (
            var property in PathPointProperties.Get(figure, segment, new CompositionContext(clock.CurrentTime.Value))
        )
        {
            if (property.Role == PathPointPropertyRole.Position)
                continue;
            PathPointDragState state = CreateThumbDragState(viewModel, property.Owner, property.Property);
            state.Thumb = view.FindThumb(state.Target, state.Property);
            list.Add(state);
        }
    }

    internal static void CoordinateAnotherControlPoint(
        List<PathPointDragState> list,
        IPathEditorView view,
        IPathEditorContext viewModel,
        PathFigure figure,
        PathSegment segment,
        // [ControlPoint, ControlPoint1, ControlPoint2] のいずれか
        IExpressionProperty<BtlPoint> property
    )
    {
        if (GetAnchor(viewModel, figure, segment, property.Name) is not { } anchor)
            return;
        var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
        foreach (
            var related in PathPointProperties.Get(figure, anchor, new CompositionContext(clock.CurrentTime.Value))
        )
        {
            if (related.Role == PathPointPropertyRole.Position || ReferenceEquals(related.Property, property))
                continue;
            PathPointDragState state = CreateThumbDragState(viewModel, related.Owner, related.Property);
            state.Thumb = view.FindThumb(state.Target, state.Property);
            list.Add(state);
        }
    }

    internal static bool IsClosed(IPathEditorContext context, PathFigure figure)
    {
        var clock = context.EditorContext.GetRequiredService<IEditorClock>();
        return figure.IsClosed.Evaluate(new CompositionContext(clock.CurrentTime.Value));
    }

    internal static PathPointDragState CreateThumbDragState(
        IPathEditorContext viewModel,
        PathSegment segment,
        IExpressionProperty<BtlPoint> property
    )
    {
        var scene = viewModel.EditorContext.GetRequiredService<Scene>();
        var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
        Rational rate = scene.GetFrameRate();
        MediaTime globalkeyTime = clock.CurrentTime.Value;

        if (property.GetKeyFrameAnimation() is KeyFrameAnimation<BtlPoint> animation)
        {
            (KeyFrame<BtlPoint>? previous, KeyFrame<BtlPoint>? next) = AnimationOperations.FindKeyFramePair(
                animation,
                globalkeyTime,
                rate
            );
            return new(property, segment, previous, next);
        }

        return new(property, segment, null, null, globalkeyTime);
    }
}
