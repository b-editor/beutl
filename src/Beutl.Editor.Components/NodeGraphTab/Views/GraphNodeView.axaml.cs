using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Language;
using Beutl.NodeGraph;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

public partial class GraphNodeView : UserControl
{
    private Point _start;
    private bool _captured;
    private Point _snapshot;
    private DragSession? _drag;
    private IDisposable? _positionDisposable;
    private IDisposable? _sizeDisposable;
    private NodePortView? _undecidedLeftNodePort;
    private NodePortView? _undecidedRightNodePort;
    private NodePortViewModel? _undecidedLeftNodePortContext;
    private NodePortViewModel? _undecidedRightNodePortContext;

    public GraphNodeView()
    {
        InitializeComponent();
        PropertyFieldsPanel.SetIsInNode(nodeContent, true);
        PropertyFieldPanel.SetGripWidth(nodeContent, FieldLayout.NodeTextInset - FieldLayout.TextInset);
        AddHandler(PointerPressedEvent, OnResizePressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnResizeHover, RoutingStrategies.Tunnel);
        PointerExited += (_, _) => { if (_resize == null) ClearValue(CursorProperty); };

        handle.PointerPressed += OnHandlePointerPressed;
        handle.PointerReleased += OnHandlePointerReleased;
        handle.PointerMoved += OnHandlePointerMoved;
        handle.PointerCaptureLost += OnHandlePointerCaptureLost;
        nodeContent.PointerPressed += OnNodeContentPointerPressed;
        nodeContent.PointerReleased += OnNodeContentPointerReleased;
        ContextRequested += OnContextRequested;

        expandToggle.GetObservable(ToggleButton.IsCheckedProperty)
            .Subscribe(v =>
            {
                bool open = v == true;
                bool changed = nodeContent.IsVisible != open;
                nodeContent.IsVisible = open;
                if (open && changed && this.IsAttachedToVisualTree())
                {
                    UiMotion.Reveal(nodeContent, UiMotion.Normal);
                }
                else
                {
                    UiMotion.Cancel(nodeContent);
                    nodeContent.Opacity = 1;
                }
            });

        this.SubscribeDataContextChange<GraphNodeViewModel>(OnDataContextAttached, OnDataContextDetached);

        LayoutUpdated += (_, _) => UpdateNodePortPosition();
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
    }

    internal bool IsHeaderFocused => handle.IsKeyboardFocusWithin;

    internal void AttachNestedPort(NodePortPoint port)
    {
        if (!nestedPortOverlay.Children.Contains(port)) nestedPortOverlay.Children.Add(port);
    }

    internal void DetachNestedPort(NodePortPoint port) => nestedPortOverlay.Children.Remove(port);

    internal void PositionNestedPort(NodePortPoint port, Point center)
    {
        if (this.TranslatePoint(center, nestedPortOverlay) is { } position)
            nestedPortOverlay.SetPosition(port, position - new Point(5, 5));
    }

    // The height alone picks the row, so a nested row's indent still drops on it. Rows hold their nested rows,
    // so the last one to start above the point is the innermost, and past its end the point is in no row.
    // An input and an output can stand side by side at one height, so the caller says which of them it looks for.
    internal NodePortView? FindPortRow(Point point, bool isInput)
    {
        NodePortView? row = null;
        double top = double.NegativeInfinity;
        foreach (NodePortView view in this.GetVisualDescendants().OfType<NodePortView>())
        {
            if (view.NamesPortOnly && (view.DataContext is InputPortViewModel) != isInput) continue;

            if (view.IsEffectivelyVisible && view.TranslatePoint(default, this) is { Y: var y } && y <= point.Y && y >= top)
            {
                row = view;
                top = y;
            }
        }

        return row != null && point.Y < top + row.DropHeight ? row : null;
    }

    private void OnDataContextDetached(GraphNodeViewModel obj)
    {
        void DetachUndecidedNodePort(ref NodePortView? port, ref NodePortViewModel? portViewModel)
        {
            if (port != null)
            {
                stackPanel.Children.Remove(port);
            }

            port = null;
            portViewModel?.Dispose();
            portViewModel = null;
        }

        _positionDisposable?.Dispose();
        _resize?.Confirm();
        _sizeDisposable?.Dispose();
        nestedPortOverlay.Children.Clear();

        DetachUndecidedNodePort(ref _undecidedLeftNodePort, ref _undecidedLeftNodePortContext);
        DetachUndecidedNodePort(ref _undecidedRightNodePort, ref _undecidedRightNodePortContext);
    }

    private void OnDataContextAttached(GraphNodeViewModel obj)
    {
        _positionDisposable = obj.Position.Subscribe(_ => UpdateNodePortPosition());
        _sizeDisposable = obj.GraphNode.EditorSize.GetObservable().Subscribe(size => ApplySize(obj, size));
        if (obj.GraphNode is IDynamicPortNode canBeAdded)
        {
            if (canBeAdded.PossibleLocation.HasFlag(NodePortLocation.Left))
            {
                _undecidedLeftNodePortContext = new InputPortViewModel(null, null, obj);
                _undecidedLeftNodePort = new NodePortView
                {
                    DataContext = _undecidedLeftNodePortContext
                };
                stackPanel.Children.Add(_undecidedLeftNodePort);
            }

            if (canBeAdded.PossibleLocation.HasFlag(NodePortLocation.Right))
            {
                _undecidedRightNodePortContext = new OutputPortViewModel(null, null, obj) { Hint = obj.NewPortHint };
                _undecidedRightNodePort = new NodePortView
                {
                    DataContext = _undecidedRightNodePortContext
                };
                stackPanel.Children.Add(_undecidedRightNodePort);
            }
        }
    }

    internal void UpdateNodePortPosition()
    {
        if (DataContext is GraphNodeViewModel viewModel)
        {
            if (viewModel.GraphNode is FallbackGraphNode fallback)
            {
                (Point input, Point output) = GetHeaderPortPositions(viewModel);
                foreach (ConnectionViewModel connection in viewModel.NodeGraphViewModel.AllConnections)
                {
                    if (connection.FallbackInput == fallback) connection.InputPortPosition.Value = input;
                    if (connection.FallbackOutput == fallback) connection.OutputPortPosition.Value = output;
                }
            }
            else if (viewModel.IsExpanded.Value)
            {
                UpdateExpandedPortPositions(viewModel);
            }
            else
            {
                UpdateCollapsedPortPositions(viewModel);
            }
        }
    }

    private void UpdateExpandedPortPositions(GraphNodeViewModel viewModel)
    {
        NodePortView[] portViews = this.GetVisualDescendants().OfType<NodePortView>().ToArray();
        var realized = new HashSet<NodeMemberViewModel>(portViews.Length);
        foreach (NodePortView portView in portViews)
        {
            portView.UpdateNodePortPosition();
            if (portView.DataContext is NodeMemberViewModel member) realized.Add(member);
        }
        PositionDeferredNestedPorts(viewModel, portViews, realized);

        _undecidedLeftNodePort?.UpdateNodePortPosition();
        _undecidedRightNodePort?.UpdateNodePortPosition();
    }

    // Connected nested ports whose own view is not realized attach to the nearest realized ancestor view.
    private static void PositionDeferredNestedPorts(
        GraphNodeViewModel viewModel, NodePortView[] portViews, HashSet<NodeMemberViewModel> realized)
    {
        Dictionary<Guid, PortAnchor>? anchors = null;
        foreach (InputPortViewModel member in viewModel.NestedItems)
        {
            if (member.Connections.Count == 0 || member.Model is not INestedInputPort nested
                || realized.Contains(member)) continue;
            // Editors may defer creating their children until first expanded.
            anchors ??= BuildPortAnchors(portViews);
            if (!anchors.TryGetValue(nested.RootMember.Id, out PortAnchor? anchor)) continue;
            NodePortView? ancestor = anchor.View;
            foreach (string segment in nested.PropertyPath)
            {
                if (anchor.Children == null || !anchor.Children.TryGetValue(segment, out PortAnchor? child)) break;
                anchor = child;
                if (anchor.View != null) ancestor = anchor.View;
            }
            if (ancestor?.GetPortPosition() is { } position)
            {
                foreach (ConnectionViewModel connection in member.Connections)
                    connection.InputPortPosition.Value = position + viewModel.Position.Value;
            }
        }
    }

    private void UpdateCollapsedPortPositions(GraphNodeViewModel viewModel)
    {
        (Point input, Point output) = GetHeaderPortPositions(viewModel);
        foreach (NodeMemberViewModel item in viewModel.EnumerateMembers())
        {
            SetCollapsedEndpoints(item, input, output);
        }

        SetCollapsedEndpoints(_undecidedLeftNodePortContext, input, output);
        SetCollapsedEndpoints(_undecidedRightNodePortContext, input, output);
    }

    private (Point Input, Point Output) GetHeaderPortPositions(GraphNodeViewModel viewModel)
    {
        Point left = viewModel.Position.Value + new Vector(0, handle.Bounds.Height / 2);
        return (left, left + new Vector(Bounds.Width, 0));
    }

    private static void SetCollapsedEndpoints(NodeMemberViewModel? member, Point input, Point output)
    {
        switch (member)
        {
            case InputPortViewModel inputPort:
                foreach (ConnectionViewModel connVM in inputPort.Connections)
                {
                    connVM.InputPortPosition.Value = input;
                }
                break;
            case OutputPortViewModel outputPort:
                foreach (ConnectionViewModel connVM in outputPort.Connections)
                {
                    connVM.OutputPortPosition.Value = output;
                }
                break;
        }
    }

    // Index the property paths as well as their roots so a large list under one root does not
    // require scanning all of its visible siblings for every deferred connected port.
    private static Dictionary<Guid, PortAnchor> BuildPortAnchors(NodePortView[] portViews)
    {
        var roots = new Dictionary<Guid, PortAnchor>();
        foreach (NodePortView view in portViews)
        {
            if (!view.IsEffectivelyVisible || view.DataContext is not NodeMemberViewModel { Model: { } model }) continue;
            Guid rootId = model is INestedInputPort nested ? nested.RootMember.Id : model.Id.Value;
            if (!roots.TryGetValue(rootId, out PortAnchor? anchor)) roots[rootId] = anchor = new PortAnchor();
            if (model is INestedInputPort child)
            {
                foreach (string segment in child.PropertyPath)
                {
                    anchor.Children ??= new Dictionary<string, PortAnchor>(StringComparer.Ordinal);
                    if (!anchor.Children.TryGetValue(segment, out PortAnchor? next))
                        anchor.Children[segment] = next = new PortAnchor();
                    anchor = next;
                }
            }
            anchor.View ??= view;
        }
        return roots;
    }

    private sealed class PortAnchor
    {
        public NodePortView? View;
        public Dictionary<string, PortAnchor>? Children;
    }

    private void OnNodeContentPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        OnReleased();
        e.Handled = true;
    }

    private void OnNodeContentPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        OnPressed();
        e.Handled = true;
    }

    private void OnHandlePointerMoved(object? sender, PointerEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(this);
        if (_captured
            && DataContext is GraphNodeViewModel { CanEdit.Value: true } viewModel
            && point.Properties.IsLeftButtonPressed
            && Parent is Canvas canvas)
        {
            // The first move opens the DragSession; null means another gesture holds history.
            _drag ??= DragSession.Begin(viewModel.EditorContext, handle, CommandNames.MoveNode, ConfirmMove, CancelMove);
            if (_drag is null)
            {
                CancelMove();
                return;
            }

            Point position = e.GetPosition(canvas);
            Point delta = position - _start;
            _start = position;
            double left = Canvas.GetLeft(this) + delta.X;
            double top = Canvas.GetTop(this) + delta.Y;

            viewModel.Position.Value = new(left, top);

            foreach (GraphNodeView? item in GetSelection())
            {
                if (item != this && item.DataContext is GraphNodeViewModel { CanEdit.Value: true } itemViewModel)
                {
                    itemViewModel.Position.Value += delta;
                }
            }

            e.Handled = true;
        }
    }

    private IEnumerable<GraphNodeView> GetSelection()
    {
        if (Parent is Canvas canvas)
        {
            return canvas.Children.Where(x => x is GraphNodeView { DataContext: GraphNodeViewModel { IsSelected.Value: true } })
                .OfType<GraphNodeView>();
        }
        else
        {
            return [];
        }
    }

    private void ClearSelection()
    {
        if (Parent is Canvas canvas)
        {
            foreach (Control item in canvas.Children)
            {
                if (item.DataContext is GraphNodeViewModel itemViewModel)
                {
                    itemViewModel.IsSelected.Value = false;
                }
            }
        }
    }

    private void OnHandlePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_captured) return;

        e.Handled = true;
        bool moved = !_snapshot.NearlyEquals(GetPoint());
        if (_drag is { } drag)
            drag.Confirm();
        else
            ConfirmMove();

        // A press that did not move the node is a click on it.
        if (moved || DataContext is not GraphNodeViewModel viewModel) return;
        if (!viewModel.CanEdit.Value && !_start.NearlyEquals(e.GetPosition(Parent as Visual))) return;
        if (e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
        {
            viewModel.IsSelected.Value = !viewModel.IsSelected.Value;
        }
        else
        {
            ClearSelection();
        }
    }

    // A drag in progress confirms through its DragSession; a press that never moved has nothing to keep.
    private void OnHandlePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_captured && _drag is null)
            CancelMove();
    }

    // Release, capture loss, playback start and detach keep the nodes where the drag reached.
    private void ConfirmMove()
    {
        _drag = null;
        _captured = false;
        OnReleased();
        if (DataContext is GraphNodeViewModel viewModel && !_snapshot.NearlyEquals(GetPoint()))
        {
            IEnumerable<GraphNodeViewModel> selection = GetSelection()
                .Where(x => x != this)
                .Select(x => (GraphNodeViewModel)x.DataContext!);
            viewModel.UpdatePosition(selection);
        }
    }

    // Escape and Undo put the moved nodes back where the model has them.
    private void CancelMove()
    {
        _drag = null;
        _captured = false;
        OnReleased();
        foreach (GraphNodeView item in GetSelection().Append(this).Distinct())
        {
            if (item.DataContext is GraphNodeViewModel { IsReadOnly: false } itemViewModel)
            {
                (double x, double y) = itemViewModel.GraphNode.Position.Value;
                itemViewModel.Position.Value = new Point(x, y);
            }
        }
    }

    public Point GetPoint()
    {
        return new(Canvas.GetLeft(this), Canvas.GetTop(this));
    }

    private void OnHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(this);
        if (point.Properties.IsLeftButtonPressed)
        {
            _start = e.GetPosition(Parent as Visual);
            _captured = true;
            _snapshot = GetPoint();

            e.Handled = true;
            OnPressed();
        }
    }

    private void OnPressed()
    {
        if (Parent is Canvas canvas)
        {
            ZIndex = canvas.Children.Max(x => x.ZIndex) + 1;
        }
    }

    private void OnReleased()
    {
        if (Parent is Canvas canvas)
        {
            int minZindex = canvas.Children.Where(x => x is GraphNodeView).Min(x => x.ZIndex);
            for (int i = 0; i < canvas.Children.Count; i++)
            {
                Control? item = canvas.Children[i];
                if (item is GraphNodeView)
                {
                    item.ZIndex -= minZindex;
                }
            }
        }
    }
}
