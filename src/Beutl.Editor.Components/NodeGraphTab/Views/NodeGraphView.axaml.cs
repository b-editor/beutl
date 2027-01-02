using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.PanAndZoom;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

public partial class NodeGraphView : UserControl
{
    private readonly CompositeDisposable _disposables = [];
    private readonly Func<PointerWheelEventArgs, bool> _usesGestureAxes;
    private Point _rightClickedPosition;
    private bool _rangeSelectionPressed;
    private readonly List<(GraphNodeView GraphNode, bool IsSelectedOriginal)> _rangeSelection = [];
    private bool _matrixUpdating;
    // While the canvas takes in what a graph has, which appears as it is; what is added afterwards fades in.
    private bool _populating;
    private FAMenuFlyout? _portDropMenu;
    private int _addNodeMenuRefreshQueued;

    // Test seam: tests reach the menu a port drop opens through this.
    internal FAMenuFlyout? PortDropMenu => _portDropMenu;

    public NodeGraphView()
        : this(NativeScrollInput.UsesGestureAxes)
    {
    }

    internal NodeGraphView(Func<PointerWheelEventArgs, bool> usesGestureAxes, Func<TopLevel, IDisposable?>? attachNativeInput = null)
    {
        _usesGestureAxes = usesGestureAxes;
        NativeScrollInput.AttachWhileShown(this, attachNativeInput);
        InitializeComponent();
        this.SubscribeDataContextChange<NodeGraphViewModel>(OnDataContextAttached, OnDataContextDetached);
        LayoutUpdated += (_, _) =>
        {
            if (DataContext is NodeGraphViewModel { PendingReveal.Value: not null })
                Dispatcher.UIThread.Post(RevealPendingNode, DispatcherPriority.Loaded);
        };

        AddHandler(PointerPressedEvent, OnNodeGraphPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnNodeGraphPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnNodeGraphPointerMoved, RoutingStrategies.Tunnel);

        zoomBorder.AddHandler(KeyDownEvent, OnGraphKeyDown, RoutingStrategies.Tunnel);
        KeyDown += OnCommandKeyDown;
        zoomBorder.AddHandler(PointerWheelChangedEvent, OnGraphPointerWheelChanged, RoutingStrategies.Tunnel);
        // Register before ZoomBorder attaches its built-in magnify handler.
        zoomBorder.AddHandler(PointerTouchPadGestureMagnifyEvent, OnGraphMagnify);
        MacOSEvents.AddSmartMagnifyHandler(zoomBorder, (_, e) =>
        {
            ResetZoom();
            e.Handled = true;
        });

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DropEvent, OnDrop);
        zoomBorder.ZoomChanged += OnZoomChanged;
    }

    private void OnGraphKeyDown(object? sender, KeyEventArgs e)
    {
        // Leave the event unhandled so the editor still receives key and text input.
        zoomBorder.EnableKeyboardNavigation = !ContextCommandInput.IsFromTextInput(e);
    }

    private void OnCommandKeyDown(object? sender, KeyEventArgs e)
        => AppHelper.GetContextCommandManager?.Invoke()?.HandleKeyDown(NodeGraphTabExtension.Instance, this, e);

    internal bool DeleteSelectedNodes(object? source)
    {
        return DataContext is NodeGraphViewModel model && model.DeleteNodes(FindNodes(source));
    }

    // The node whose header has the focus, or the one that is selected. With several selected, none is meant.
    internal GraphNodeView? FindNodeToRename(object? source)
    {
        GraphNodeView? node = (source as Visual)?.FindAncestorOfType<GraphNodeView>(includeSelf: true) is { IsHeaderFocused: true } focused
            ? focused
            : GetNodes(selection: true).Take(2).ToArray() is [var selected] ? selected : null;
        return node is { DataContext: GraphNodeViewModel { CanEdit.Value: true } } ? node : null;
    }

    private void OnGraphPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.KeyModifiers == KeyGestureHelper.GetCommandModifier())
        {
            Point point = e.GetPosition(canvas);
            zoomBorder.ZoomDeltaTo(e.Delta.Y, point.X, point.Y, true);
            e.Handled = true;
        }
        else if (_usesGestureAxes(e) && !IsInScrollingTextBox(e.Source))
        {
            // Match the timeline's scroll distance and preserve the OS gesture axes/direction.
            zoomBorder.PanDelta(e.Delta.X * 50, e.Delta.Y * 50, true);
            e.Handled = true;
        }
    }

    // A script too long for its field scrolls there, as it does with a mouse wheel.
    private static bool IsInScrollingTextBox(object? source)
        => source is Visual visual
           && visual.FindAncestorOfType<TextBox>(includeSelf: true) is { } box
           && box.FindDescendantOfType<ScrollViewer>() is { } scroll
           && (scroll.ScrollBarMaximum.X > 0 || scroll.ScrollBarMaximum.Y > 0);

    private void OnGraphMagnify(object? sender, PointerDeltaEventArgs e)
    {
        if (NativeScrollInput.TryGetMagnifyFactor(e, out double factor))
        {
            Point point = e.GetPosition(canvas);
            zoomBorder.ZoomTo(factor, point.X, point.Y, true);
        }
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not NodeGraphViewModel { CanEdit.Value: true } viewModel) return;

        Point pointer = e.GetPosition(canvas);
        foreach (string template in e.DataTransfer.TryGetValues(BeutlDataFormats.GroupNodeTemplate) ?? [])
        {
            viewModel.AddTemplateUnderPointer(template, pointer);
            pointer += new Point(24, 24);
        }

        if (e.DataTransfer.TryGetValue(BeutlDataFormats.GraphNode) is { } typeName
            && TypeFormat.ToType(typeName) is { } item)
        {
            string? libraryItemId = e.DataTransfer.TryGetValue(BeutlDataFormats.LibraryItemId);
            viewModel.AddNodeUnderPointer(item, pointer, libraryItemId);
        }
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if ((e.DataTransfer.Contains(BeutlDataFormats.GraphNode) || e.DataTransfer.Contains(BeutlDataFormats.GroupNodeTemplate))
            && DataContext is NodeGraphViewModel { CanEdit.Value: true })
        {
            e.DragEffects = DragDropEffects.Copy;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnZoomChanged(object sender, ZoomChangedEventArgs e)
    {
        if (DataContext is NodeGraphViewModel viewModel)
        {
            _matrixUpdating = true;
            viewModel.Matrix.Value = zoomBorder.Matrix;
            _matrixUpdating = false;
        }

        if (_rangeSelectionPressed)
        {
            UpdateRangeSelection();
        }
    }

    // VisualTreeからデタッチされて、再度アタッチされた後のレイアウトでZoomBorderのMatrixがリセットされてしまうため、レイアウト更新後にMatrixを再設定する
    private Matrix? _initialMatrix;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        GraphNodeRegistry.Changed += OnNodeRegistryChanged;
        _initialMatrix = (DataContext as NodeGraphViewModel)?.Matrix.Value;
        LayoutUpdated += OnLayoutUpdated;

        void OnLayoutUpdated(object? sender, EventArgs eventArgs)
        {
            if (_initialMatrix.HasValue)
            {
                zoomBorder.SetMatrix(_initialMatrix.Value, true);
            }
            LayoutUpdated -= OnLayoutUpdated;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        GraphNodeRegistry.Changed -= OnNodeRegistryChanged;
        ClearAddNodeMenu();
        base.OnDetachedFromVisualTree(e);
    }

    private void UpdateRangeSelection()
    {
        foreach ((GraphNodeView? node, bool isSelectedOriginal) in _rangeSelection)
        {
            if (node.DataContext is GraphNodeViewModel nodeViewModel)
            {
                nodeViewModel.IsSelected.Value = isSelectedOriginal;
            }
        }

        _rangeSelection.Clear();
        Rect rect = overlay.SelectionRange.Normalize();

        foreach (Control item in canvas.Children)
        {
            if (item is GraphNodeView { DataContext: GraphNodeViewModel nodeViewModel } nodeView)
            {
                var bounds = new Rect(nodeView.GetPoint(), nodeView.Bounds.Size);
                if (rect.Intersects(bounds))
                {
                    _rangeSelection.Add((nodeView, nodeViewModel.IsSelected.Value));
                    nodeViewModel.IsSelected.Value = true;
                }
            }
        }
    }

    private void OnNodeGraphPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_rangeSelectionPressed)
        {
            PointerPoint point = e.GetCurrentPoint(canvas);
            Rect rect = overlay.SelectionRange;
            overlay.SelectionRange = new(rect.Position, point.Position);
            UpdateRangeSelection();
        }
    }

    private void OnNodeGraphPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_rangeSelectionPressed)
        {
            overlay.SelectionRange = default;
            _rangeSelection.Clear();
            _rangeSelectionPressed = false;
        }
    }

    private void OnNodeGraphPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(canvas);
        if (point.Properties.IsRightButtonPressed)
        {
            _rightClickedPosition = point.Position;
        }
        else if (point.Properties.IsLeftButtonPressed)
        {
            if (e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta
                && e.Source is ZoomBorder)
            {
                zoomBorder.Focus();
                _rangeSelectionPressed = true;
                overlay.SelectionRange = new(point.Position, default(Size));
                e.Handled = true;
            }
        }
    }

    private void OnNodeRegistryChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _addNodeMenuRefreshQueued, 1) != 0)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _addNodeMenuRefreshQueued, 0);
            if (this.IsAttachedToVisualTree())
                RebuildAddNodeMenu();
        }, DispatcherPriority.Background);
    }

    private void CanvasMenuOpening(object? sender, EventArgs e)
    {
        RebuildAddNodeMenu();
        PreparePasteItem(pasteItem);
        fitAllItem.IsEnabled = CanFit(selection: false);
        fitSelectionItem.IsEnabled = CanFit(selection: true);
        fitAllItem.InputGesture = GetCommandGestureExtension.GetKeyGesture(typeof(NodeGraphTabExtension), NodeGraphTabExtension.FitAllCommandId);
        fitSelectionItem.InputGesture = GetCommandGestureExtension.GetKeyGesture(typeof(NodeGraphTabExtension), NodeGraphTabExtension.FitSelectionCommandId);
    }

    private void ClearAddNodeMenu()
    {
        zoomBorder.ContextFlyout?.Hide();
        addNode.Items.Clear();
    }

    private void RebuildAddNodeMenu()
    {
        addNode.Items.Clear();
        if (DataContext is not NodeGraphViewModel viewModel)
            return;

        Func<Type, bool> isAvailable = NodeGraphMutationService.GetNodeTypeFilter(viewModel.NodeGraph);
        LibraryService? library = viewModel.EditorContext.GetService<LibraryService>();
        foreach (GraphNodeRegistry.BaseRegistryItem registry in NodeMenuCatalog.GetItems(library))
        {
            if (CreateMenuItem(registry, CreateNodeItem) is { } item)
                addNode.Items.Add(item);
        }

        Control? CreateNodeItem(GraphNodeRegistry.RegistryItem item)
        {
            if (!isAvailable(item.Type)) return null;
            var menuItem = new FAMenuFlyoutItem { Text = item.DisplayName, DataContext = item };
            menuItem.Click += AddNodeClick;
            return menuItem;
        }
    }

    private static Control? CreateMenuItem(GraphNodeRegistry.BaseRegistryItem item,
        Func<GraphNodeRegistry.RegistryItem, Control?> createNodeItem)
    {
        if (item is GraphNodeRegistry.GroupableRegistryItem group)
        {
            var subMenu = new FAMenuFlyoutSubItem { Text = group.DisplayName };
            foreach (GraphNodeRegistry.BaseRegistryItem child in group.Items)
            {
                if (CreateMenuItem(child, createNodeItem) is { } childItem)
                    subMenu.Items.Add(childItem);
            }
            return subMenu.Items.Count > 0 ? subMenu : null;
        }

        return item is GraphNodeRegistry.RegistryItem node ? createNodeItem(node) : null;
    }

    internal void ShowCompatibleNodeMenu(NodePortViewModel source, Point canvasPoint)
    {
        if (DataContext is not NodeGraphViewModel viewModel
            || source.GraphNodeViewModel.NodeGraphViewModel != viewModel
            || source.Model is not { } sourcePort
            || canvas.TranslatePoint(canvasPoint, zoomBorder) is not { } viewportPoint
            || !new Rect(zoomBorder.Bounds.Size).Contains(viewportPoint))
            return;

        _portDropMenu?.Hide();
        LibraryService? library = viewModel.EditorContext.GetService<LibraryService>();
        IList<GraphNodeRegistry.BaseRegistryItem> registered = NodeMenuCatalog.GetItems(library);
        var candidates = CompatibleNodeFinder.Find(viewModel.NodeGraph, sourcePort, registered);
        FAMenuFlyout? menu = null;
        var items = new List<Control>();
        foreach (GraphNodeRegistry.BaseRegistryItem registry in registered)
        {
            if (CreateMenuItem(registry, CreateCandidateItem) is { } item) items.Add(item);
        }
        if (items.Count == 0) return;

        menu = new FAMenuFlyout { Placement = PlacementMode.Pointer };
        foreach (var item in items) menu.Items.Add(item);
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_portDropMenu, menu)) _portDropMenu = null;
        };
        _portDropMenu = menu;
        menu.ShowAt(canvas, true);

        Control? CreateCandidateItem(GraphNodeRegistry.RegistryItem nodeRegistry)
        {
            if (!candidates.TryGetValue(nodeRegistry, out CompatibleNodeFinder.Candidate? candidate))
                return null;

            if (candidate.Ports.Count == 1)
            {
                var nodeItem = new FAMenuFlyoutItem { Text = nodeRegistry.DisplayName };
                CompatibleNodeFinder.PortChoice? port = candidate.Ports[0];
                nodeItem.Click += (_, _) => AddConnectedNode(candidate, port);
                return nodeItem;
            }
            else
            {
                var nodeItem = new FAMenuFlyoutSubItem { Text = nodeRegistry.DisplayName };
                foreach (CompatibleNodeFinder.PortChoice? port in candidate.Ports)
                {
                    var portItem = new FAMenuFlyoutItem { Text = port!.DisplayName };
                    portItem.Click += (_, _) => AddConnectedNode(candidate, port);
                    nodeItem.Items.Add(portItem);
                }
                return nodeItem;
            }
        }

        void AddConnectedNode(CompatibleNodeFinder.Candidate candidate, CompatibleNodeFinder.PortChoice? choice)
        {
            try
            {
                if (DataContext == viewModel && source.Model == sourcePort)
                    viewModel.TryAddSuggestedNode(candidate, choice, sourcePort, canvasPoint);
            }
            finally
            {
                menu?.Hide();
            }
        }
    }

    private void AddNodeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is NodeGraphViewModel viewModel
            && sender is FAMenuFlyoutItem { DataContext: GraphNodeRegistry.RegistryItem item })
        {
            viewModel.AddNodePort(item.Type, _rightClickedPosition);
        }
    }

    // Listed each time the menu opens, however it is opened: templates are files, saved from any graph.
    private void CanvasMenuOpened(object? sender, EventArgs e)
    {
        if (DataContext is not NodeGraphViewModel viewModel)
            return;

        templatesMenu.Items.Clear();
        foreach (Beutl.NodeGraph.Nodes.Group.GroupNodeTemplate template in viewModel.Templates.List())
        {
            var item = new FAMenuFlyoutItem { Text = template.Name };
            item.Click += (_, _) => viewModel.AddTemplate(template, _rightClickedPosition);
            templatesMenu.Items.Add(item);
        }

        if (templatesMenu.Items.Count == 0)
            templatesMenu.Items.Add(new FAMenuFlyoutItem { Text = NodeGraphStrings.Template_None, IsEnabled = false });
    }

    private void FitAllClick(object? sender, RoutedEventArgs e) => Fit(selection: false);

    private void FitSelectionClick(object? sender, RoutedEventArgs e) => Fit(selection: true);

    internal bool CanFit(bool selection) => GetNodes(selection).Any();

    // Brings all nodes, or the selected ones, into view. A few nodes are not shown larger than they are.
    internal void Fit(bool selection)
    {
        const double Margin = 32;
        Rect[] nodes = [.. GetNodes(selection).Select(node => new Rect(node.GetPoint(), node.Bounds.Size))];
        Size viewport = zoomBorder.Bounds.Size;
        if (nodes.Length == 0 || viewport.Width <= 0 || viewport.Height <= 0) return;

        Rect area = nodes.Aggregate((all, node) => all.Union(node));
        double scale = Math.Min(1, Math.Min(
            Math.Max(1, viewport.Width - Margin * 2) / Math.Max(1, area.Width),
            Math.Max(1, viewport.Height - Margin * 2) / Math.Max(1, area.Height)));
        zoomBorder.SetMatrix(
            Matrix.CreateTranslation(-area.Center.X, -area.Center.Y) * Matrix.CreateScale(scale, scale)
            * Matrix.CreateTranslation(viewport.Width / 2, viewport.Height / 2),
            true);
    }

    private IEnumerable<GraphNodeView> GetNodes(bool selection)
        => canvas.Children.OfType<GraphNodeView>()
            .Where(node => !selection || node.DataContext is GraphNodeViewModel { IsSelected.Value: true });

    private void ResetZoomClick(object? sender, RoutedEventArgs e) => ResetZoom();

    private void ResetZoom()
    {
        zoomBorder.Zoom(1, zoomBorder.OffsetX, zoomBorder.OffsetY);
    }

    internal static ConnectionLine CreateLine(ConnectionViewModel connVM)
    {
        var line = new ConnectionLine()
        {
            [!Line.StartPointProperty] = connVM.InputPortPosition.ToBinding(),
            [!Line.EndPointProperty] = connVM.OutputPortPosition.ToBinding(),
            [!ConnectionLine.InputPortProperty] = connVM.InputPortVM.ToBinding(),
            [!ConnectionLine.OutputPortProperty] = connVM.OutputPortVM.ToBinding(),
            [!IsVisibleProperty] = connVM.InputPortVM.CombineLatest(connVM.OutputPortVM, (input, output) =>
                (input != null || connVM.FallbackInput != null) && (output != null || connVM.FallbackOutput != null)).ToBinding(),
            ConnectionViewModel = connVM
        };
        if (connVM.HasFallback)
        {
            line.StrokeDashArray = [3, 2];
            var disconnect = new FAMenuFlyoutItem { Text = Strings.Disconnect };
            disconnect.Click += (_, _) => connVM.Disconnect();
            var flyout = new FAMenuFlyout();
            flyout.Items.Add(disconnect);
            flyout.Opening += (_, _) => disconnect.IsEnabled = connVM.CanEdit;
            line.ContextFlyout = flyout;
        }
        return line;
    }

    // A reset takes everything in again, as when the graph opens.
    private void PopulateUntilIdle()
    {
        _populating = true;
        Dispatcher.UIThread.Post(() => _populating = false, DispatcherPriority.Background);
    }

    private bool HasNodeComingIn(ConnectionViewModel connVM)
    {
        foreach (Control child in canvas.Children)
        {
            if (child is GraphNodeView { DataContext: GraphNodeViewModel nodeVM, Opacity: < 1 }
                && (nodeVM == connVM.InputPortVM.Value?.GraphNodeViewModel || nodeVM.GraphNode == connVM.FallbackInput
                    || nodeVM == connVM.OutputPortVM.Value?.GraphNodeViewModel || nodeVM.GraphNode == connVM.FallbackOutput))
            {
                return true;
            }
        }

        return false;
    }

    private void InitializeConnectionPositions(ConnectionViewModel connVM)
    {
        foreach (Control child in canvas.Children)
        {
            if (child is GraphNodeView { DataContext: GraphNodeViewModel nodeVM } nodeView)
            {
                bool hasInput = nodeVM == connVM.InputPortVM.Value?.GraphNodeViewModel || nodeVM.GraphNode == connVM.FallbackInput;
                bool hasOutput = nodeVM == connVM.OutputPortVM.Value?.GraphNodeViewModel || nodeVM.GraphNode == connVM.FallbackOutput;

                if (hasInput || hasOutput)
                {
                    nodeView.UpdateNodePortPosition();
                    if (hasInput && hasOutput) break;
                }
            }
        }
    }

    private void OnDataContextAttached(NodeGraphViewModel obj)
    {
        _populating = true;
        obj.Nodes.ForEachItem(
                node =>
                {
                    var control = new GraphNodeView() { DataContext = node };
                    canvas.Children.Add(control);
                    if (!_populating)
                        UiMotion.FadeIn(control, UiMotion.Normal);
                },
                node =>
                {
                    Control? control = canvas.Children.FirstOrDefault(x => x.DataContext == node);
                    if (control != null)
                    {
                        canvas.Children.Remove(control);
                    }
                },
                () =>
                {
                    RemoveCanvasChildren<GraphNodeView>();
                    PopulateUntilIdle();
                })
            .DisposeWith(_disposables);

        obj.AllConnections.ForEachItem(
                connVM =>
                {
                    ConnectionLine line = CreateLine(connVM);
                    canvas.Children.Insert(0, line);
                    InitializeConnectionPositions(connVM);
                    // A connection comes in with a node it brings in, which also hides an end the node has not laid out
                    // yet. A wire drawn between nodes that were already there shows as it was drawn.
                    if (!_populating && HasNodeComingIn(connVM))
                        UiMotion.FadeIn(line, UiMotion.Normal);
                },
                connVM =>
                {
                    for (int i = canvas.Children.Count - 1; i >= 0; i--)
                    {
                        if (canvas.Children[i] is ConnectionLine line && line.ConnectionViewModel == connVM)
                        {
                            canvas.Children.RemoveAt(i);
                            break;
                        }
                    }
                },
                () =>
                {
                    RemoveCanvasChildren<ConnectionLine>();
                    PopulateUntilIdle();
                })
            .DisposeWith(_disposables);
        _populating = false;

        obj.Matrix.Where(_ => !_matrixUpdating)
            .Subscribe(m => zoomBorder.SetMatrix(m, true))
            .DisposeWith(_disposables);
        obj.PendingReveal.Where(target => target is not null)
            .Subscribe(_ => Dispatcher.UIThread.Post(RevealPendingNode, DispatcherPriority.Loaded))
            .DisposeWith(_disposables);
    }

    private void RevealPendingNode()
    {
        if (DataContext is not NodeGraphViewModel { PendingReveal.Value: { } target } graph
            || !this.IsAttachedToVisualTree() || !IsEffectivelyVisible
            || zoomBorder.Bounds.Width <= 0 || zoomBorder.Bounds.Height <= 0)
            return;

        if (!graph.Nodes.Contains(target))
        {
            graph.PendingReveal.Value = null;
            return;
        }

        var view = canvas.Children.OfType<GraphNodeView>().FirstOrDefault(node => node.DataContext == target);
        if (view is null || view.Bounds.Width <= 0 || view.Bounds.Height <= 0
            || view.TranslatePoint(new Point(view.Bounds.Width / 2, view.Bounds.Height / 2), zoomBorder) is not { } center)
            return;

        graph.PendingReveal.Value = null;
        var viewportCenter = new Point(zoomBorder.Bounds.Width / 2, zoomBorder.Bounds.Height / 2);
        zoomBorder.SetMatrix(zoomBorder.Matrix * Matrix.CreateTranslation(viewportCenter - center), true);
    }

    private void RemoveCanvasChildren<T>()
        where T : Control
    {
        for (int i = canvas.Children.Count - 1; i >= 0; i--)
        {
            if (canvas.Children[i] is T)
            {
                canvas.Children.RemoveAt(i);
            }
        }
    }

    private void OnDataContextDetached(NodeGraphViewModel obj)
    {
        ClearAddNodeMenu();
        _portDropMenu?.Hide();
        _portDropMenu = null;
        _disposables.Clear();
        canvas.Children.Clear();
    }
}
