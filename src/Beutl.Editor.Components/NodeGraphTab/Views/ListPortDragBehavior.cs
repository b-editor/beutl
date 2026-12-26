using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Xaml.Interactivity;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

public sealed class ListPortDragBehavior : Behavior<NodePortPoint>
{
    private enum DragDirection
    {
        None,
        Vertical,
        Horizontal,
    }

    private const double DragThreshold = 5;

    private DragDirection _direction;
    private bool _enableDrag;
    private bool _dragStarted;
    private Point _start;
    private int _draggedIndex;
    private int _targetIndex;
    private StackPanel? _stackPanel;
    private Canvas? _canvas;
    private ConnectionLine? _tempLine;
    private Point _lastCanvasPoint;
    private DragSession? _drag;

    protected override void OnAttached()
    {
        base.OnAttached();
        if (AssociatedObject != null)
        {
            AssociatedObject.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
            AssociatedObject.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
            AssociatedObject.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel);
            AssociatedObject.AddHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost);
        }
    }

    protected override void OnDetaching()
    {
        base.OnDetaching();
        _drag?.Confirm();
        if (AssociatedObject != null)
        {
            AssociatedObject.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
            AssociatedObject.RemoveHandler(InputElement.PointerMovedEvent, OnPointerMoved);
            AssociatedObject.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
            AssociatedObject.RemoveHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost);
        }
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (AssociatedObject == null)
            return;

        if (e.ClickCount == 2)
        {
            if (AssociatedObject.Tag is ConnectionViewModel connVM)
            {
                connVM.Disconnect();
            }
            e.Handled = true;
            return;
        }

        PointerPoint point = e.GetCurrentPoint(AssociatedObject);
        if (point.Properties.IsLeftButtonPressed)
        {
            _stackPanel = AssociatedObject.FindAncestorOfType<StackPanel>();
            _canvas = AssociatedObject.FindAncestorOfType<Canvas>();
            if (_stackPanel != null)
            {
                _enableDrag = true;
                _dragStarted = false;
                _direction = DragDirection.None;
                _start = e.GetPosition(_stackPanel);
                _draggedIndex = _stackPanel.Children.IndexOf(AssociatedObject);
                _targetIndex = -1;

                AddTransforms();

                e.Handled = true;
                e.Pointer.Capture(AssociatedObject);
            }
        }
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_enableDrag || AssociatedObject == null || _stackPanel == null)
            return;

        Point position = e.GetPosition(_stackPanel);
        double deltaX = position.X - _start.X;
        double deltaY = position.Y - _start.Y;

        if (!_dragStarted)
        {
            if (Math.Abs(deltaX) < DragThreshold && Math.Abs(deltaY) < DragThreshold)
            {
                e.Handled = true;
                return;
            }

            // Past the threshold the DragSession opens; null means another gesture holds history.
            if (AssociatedObject.DataContext is NodePortViewModel viewModel)
            {
                _drag = DragSession.Begin(
                    viewModel.GraphNodeViewModel.EditorContext,
                    AssociatedObject,
                    CommandNames.MoveConnection,
                    ConfirmDrag,
                    CancelDrag
                );
            }

            if (_drag is null)
            {
                CancelDrag();
                e.Handled = true;
                return;
            }

            _dragStarted = true;
            _direction = Math.Abs(deltaY) > Math.Abs(deltaX) ? DragDirection.Vertical : DragDirection.Horizontal;
        }

        if (_canvas != null)
            _lastCanvasPoint = e.GetPosition(_canvas);

        if (_direction == DragDirection.Vertical)
        {
            MoveVertical(deltaY);
        }
        else if (_direction == DragDirection.Horizontal)
        {
            MoveHorizontal(e);
        }

        e.Handled = true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_enableDrag)
            return;

        if (_canvas != null)
            _lastCanvasPoint = e.GetPosition(_canvas);

        if (_drag is { } drag)
            drag.Confirm();
        else
            CleanUp();

        e.Handled = true;
        e.Pointer.Capture(null);
    }

    // A drag in progress confirms through its DragSession; a press that never moved has nothing to keep.
    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_enableDrag && _drag is null)
            CleanUp();
    }

    // Release, capture loss, playback start and detach keep the slot order or the rewiring the drag reached.
    private void ConfirmDrag()
    {
        _drag = null;
        if (_direction == DragDirection.Vertical)
        {
            ReleaseVertical();
        }
        else if (_direction == DragDirection.Horizontal)
        {
            ReleaseHorizontal(_lastCanvasPoint);
        }

        CleanUp();
    }

    // Escape and Undo put the slots back and drop the line without rewiring.
    private void CancelDrag()
    {
        _drag = null;
        RemoveTransforms();
        AssociatedObject?.FindAncestorOfType<NodePortView>()?.UpdateNodePortPosition();
        CleanUp();
    }

    private void MoveVertical(double delta)
    {
        if (_stackPanel == null || AssociatedObject?.RenderTransform == null)
            return;

        SetTranslateTransform(AssociatedObject, 0, delta);

        _targetIndex = -1;
        Rect draggedBounds = AssociatedObject.Bounds;
        double draggedStart = draggedBounds.Y;
        double draggedDeltaStart = draggedBounds.Y + delta;
        double draggedDeltaEnd = draggedBounds.Y + delta + draggedBounds.Height;

        int connectedCount = _stackPanel.Children.Count - 1; // exclude placeholder
        for (int i = 0; i < connectedCount; i++)
        {
            if (
                _stackPanel.Children[i] is not NodePortPoint target
                || ReferenceEquals(target, AssociatedObject)
                || target.RenderTransform == null
            )
            {
                continue;
            }

            Rect targetBounds = target.Bounds;
            double targetStart = targetBounds.Y;
            double targetMid = targetBounds.Y + targetBounds.Height / 2;

            if (targetStart > draggedStart && draggedDeltaEnd >= targetMid)
            {
                SetTranslateTransform(target, 0, -draggedBounds.Height);
                _targetIndex = _targetIndex == -1 ? i : Math.Max(i, _targetIndex);
            }
            else if (targetStart < draggedStart && draggedDeltaStart <= targetMid)
            {
                SetTranslateTransform(target, 0, draggedBounds.Height);
                _targetIndex = _targetIndex == -1 ? i : Math.Min(i, _targetIndex);
            }
            else
            {
                SetTranslateTransform(target, 0, 0);
            }
        }

        AssociatedObject?.FindAncestorOfType<NodePortView>()?.UpdateNodePortPosition();
    }

    private void ReleaseVertical()
    {
        RemoveTransforms();

        if (_draggedIndex >= 0 && _targetIndex >= 0 && _draggedIndex != _targetIndex)
        {
            if (AssociatedObject?.DataContext is NodePortViewModel portViewModel)
            {
                portViewModel.MoveConnectionSlot(_draggedIndex, _targetIndex);
            }
        }
    }

    private void MoveHorizontal(PointerEventArgs e)
    {
        if (_canvas == null || AssociatedObject == null)
            return;

        bool input = AssociatedObject.DataContext is InputPortViewModel;
        if (_tempLine == null)
        {
            _tempLine = new ConnectionLine();
            if (AssociatedObject.TranslatePoint(new(5, 5), _canvas) is { } portPosition)
            {
                if (input)
                {
                    _tempLine.StartPoint = portPosition;
                }
                else
                {
                    _tempLine.EndPoint = portPosition;
                }
            }
            _canvas.Children.Insert(0, _tempLine);
        }

        Point end = FindWireEnd(e.GetPosition(_canvas));
        if (input)
        {
            _tempLine.EndPoint = end;
        }
        else
        {
            _tempLine.StartPoint = end;
        }
    }

    // The wire's free end follows the pointer, and snaps to the point of a port the slot can move to.
    private Point FindWireEnd(Point canvasPoint) =>
        _canvas != null
        && AssociatedObject is { Tag: ConnectionViewModel connVM, DataContext: NodePortViewModel portVM }
        && NodePortPoint.FindDropTarget(_canvas, canvasPoint) is { DataContext: NodePortViewModel targetVM } target
        && portVM.CanRewireListSlot(connVM, targetVM)
        && target.TranslatePoint(new(5, 5), _canvas) is { } center
            ? center
            : canvasPoint;

    private void ReleaseHorizontal(Point canvasPoint)
    {
        if (_tempLine != null && _canvas != null)
        {
            _canvas.Children.Remove(_tempLine);
            _tempLine = null;
        }

        if (
            _canvas != null
            && AssociatedObject is { Tag: ConnectionViewModel connVM, DataContext: NodePortViewModel portVM }
            && NodePortPoint.FindDropTarget(_canvas, canvasPoint)?.DataContext is NodePortViewModel targetVM
            && targetVM != portVM
        )
        {
            portVM.RewireListSlot(connVM, targetVM);
        }
    }

    private void AddTransforms()
    {
        if (_stackPanel == null)
            return;
        int connectedCount = _stackPanel.Children.Count - 1;
        for (int i = 0; i < connectedCount; i++)
        {
            if (_stackPanel.Children[i] is NodePortPoint sp)
            {
                SetTranslateTransform(sp, 0, 0);
            }
        }
    }

    private void RemoveTransforms()
    {
        if (_stackPanel == null)
            return;
        int connectedCount = _stackPanel.Children.Count - 1;
        for (int i = 0; i < connectedCount; i++)
        {
            if (_stackPanel.Children[i] is NodePortPoint sp)
            {
                sp.RenderTransform = null;
            }
        }
    }

    private void CleanUp()
    {
        if (_tempLine != null && _canvas != null)
        {
            _canvas.Children.Remove(_tempLine);
        }
        _tempLine = null;
        _enableDrag = false;
        _dragStarted = false;
        _direction = DragDirection.None;
        _stackPanel = null;
        _canvas = null;
    }

    private static void SetTranslateTransform(Control control, double x, double y)
    {
        var transformBuilder = new TransformOperations.Builder(1);
        transformBuilder.AppendTranslate(x, y);
        control.RenderTransform = transformBuilder.Build();
    }
}
