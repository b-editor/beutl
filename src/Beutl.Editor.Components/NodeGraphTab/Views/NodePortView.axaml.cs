using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Xaml.Interactivity;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Utilities;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

public partial class NodePortView : UserControl
{
    // Of the columns for the ports, between which the fields lie.
    private const double PortColumn = 10;
    // From the edge of a field to the end of its value. The name of an output ends there too.
    private const double ValueInset = 12;
    // Between two names that share a row.
    private const double NameGap = 8;

    // Of a row that only names its port, and of one with a field, which keeps it while a wire takes the place of the field.
    private const double NameHeight = 24;
    private const double FieldHeight = 32;
    // Of the first line of a text that fills its field.
    private const double TextMiddle = 19;
    private const double PointRadius = 5;

    private readonly CompositeDisposable _disposables = [];
    private NodePortPoint? portPt;
    private StackPanel? _listNodePortPanel;
    private GraphNodeView? _nodeView;
    private Control? _editor;
    private TrimmedTextBlock? _label;
    // The label at the height of the port.
    private Panel? _name;

    // The original editor context owns this control; the port view model only owns the binding.
    public Control? ProvidedEditor { get; init; }

    public NodePortView()
    {
        InitializeComponent();
        this.SubscribeDataContextChange<NodeMemberViewModel>(OnDataContextAttached, OnDataContextDetached);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _nodeView = this.FindAncestorOfType<GraphNodeView>();
        if (ProvidedEditor != null && portPt != null) _nodeView?.AttachNestedPort(portPt);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (ProvidedEditor != null && portPt != null) _nodeView?.DetachNestedPort(portPt);
        _nodeView = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextDetached(NodeMemberViewModel obj)
    {
        if (ProvidedEditor != null && portPt != null) _nodeView?.DetachNestedPort(portPt);
        _disposables.Clear();
        grid.Children.Clear();
        grid.MinHeight = 0;
        ClearValue(IsVisibleProperty);

        _editor = null;
        _label = null;
        _name = null;
        portPt = null;
        _listNodePortPanel = null;
    }

    // Whether the row has nothing to edit, connected or not.
    internal bool NamesPortOnly => _editor is null && DataContext is NodePortViewModel;

    // What the name takes of a row that it shares with another.
    internal double NameWidth => _label is null ? 0
        : PortColumn + (DataContext is OutputPortViewModel ? ValueInset : FieldLayout.NodeTextInset) + NameGap / 2
          + PropertyFieldPanel.MeasureName(_label, _label.Text) - PropertyFieldPanel.NameMargin;

    // How far below the top of the row its port is: at the middle of the name, or of the box when the name lies above that.
    private double PortY
    {
        get
        {
            if (_editor is null) return NameHeight / 2;
            // A wire is in its place.
            if (!_editor.IsAttachedToVisualTree()) return FieldHeight / 2;
            return FieldIn(_editor) switch
            {
                VectorEditorBase { FieldRow.IsNarrow: true } => Bounds.Height - FieldHeight / 2,
                StringEditor editor when editor.Classes.Contains("multiline") => TextMiddle,
                _ => FieldHeight / 2,
            };
        }
    }

    // The field in what the host makes for an input, which can put it in a row that follows links or separates its numbers.
    private static PropertyEditor? FieldIn(Control? control) => control switch
    {
        PropertyEditor editor => editor,
        PropertyLinkRow { Editor: PropertyEditor editor } => editor,
        ComponentEditors { Combined: PropertyEditor editor } => editor,
        _ => null,
    };

    internal void UpdateNodePortPosition()
    {
        if (ProvidedEditor is null && portPt is not null && portPt.Margin.Top != PortY - PointRadius)
            portPt.Margin = new Thickness(portPt.Margin.Left, PortY - PointRadius, 0, 0);

        if (_nodeView is { DataContext: GraphNodeViewModel nodeViewModel }
            && DataContext is NodePortViewModel viewModel
            && nodeViewModel.IsExpanded.Value)
        {
            if (_listNodePortPanel != null)
            {
                for (int i = 0; i < _listNodePortPanel.Children.Count - 1; i++) // skip placeholder
                {
                    if (_listNodePortPanel.Children[i] is NodePortPoint sp
                        && sp.Tag is ConnectionViewModel connVM)
                    {
                        Point? pos = sp.TranslatePoint(new(5, 5), _nodeView);
                        if (pos.HasValue)
                        {
                            Point canvasPos = pos.Value + nodeViewModel.Position.Value;
                            if (viewModel is InputPortViewModel)
                                connVM.InputPortPosition.Value = canvasPos;
                            else
                                connVM.OutputPortPosition.Value = canvasPos;
                        }
                    }
                }
            }
            else if (portPt != null)
            {
                if (ProvidedEditor != null)
                {
                    portPt.IsVisible = IsEffectivelyVisible;
                    if (IsEffectivelyVisible && GetPortPosition() is { } center)
                        _nodeView.PositionNestedPort(portPt, center);
                }
                Point? pos = GetPortPosition();
                if (pos.HasValue)
                {
                    Point canvasPos = pos.Value + nodeViewModel.Position.Value;
                    if (viewModel is InputPortViewModel)
                    {
                        foreach (ConnectionViewModel connVM in viewModel.Connections)
                        {
                            connVM.InputPortPosition.Value = canvasPos;
                        }
                    }
                    else
                    {
                        foreach (ConnectionViewModel connVM in viewModel.Connections)
                        {
                            connVM.OutputPortPosition.Value = canvasPos;
                        }
                    }
                }
            }
        }
    }

    // The point a wire dropped on this row lands on, after a list port's slots: none when the row shows no point
    // or its point is disabled.
    internal NodePortPoint? DropTarget
        => (portPt ?? _listNodePortPanel?.Children[^1] as NodePortPoint) is { IsEffectivelyEnabled: true } point ? point : null;

    // An expanded editor's content holds other rows, so a wire drops only on its header.
    internal double DropHeight
        => _editor != null
           && NameScope.GetNameScope(_editor)?.Find<Control>("expandToggle") is { IsEffectivelyVisible: true } header
           && header.TranslatePoint(new Point(0, header.Bounds.Height + header.Margin.Bottom), this) is { } bottom
            ? bottom.Y
            : Bounds.Height;

    internal Point? GetPortPosition()
    {
        if (_nodeView == null) return null;
        double edge = DataContext is InputPortViewModel ? 0 : _nodeView.Bounds.Width;
        if (IsEffectivelyVisible && portPt != null)
        {
            if (ProvidedEditor != null && this.TranslatePoint(new Point(0, PortY), _nodeView) is { } row)
                return new Point(edge, row.Y);
            return portPt.TranslatePoint(new(5, 5), _nodeView);
        }
        // Object editors hide their content panel, leaving the header above it visible.
        Control? visibleParent = this.GetVisualAncestors().OfType<Control>()
            .FirstOrDefault(control => control.IsEffectivelyVisible);
        return visibleParent?.TranslatePoint(new Point(0, FieldHeight / 2), _nodeView) is { } header
            ? new Point(edge, header.Y) : null;
    }

    private void InitNodePortPoint(NodePortViewModel obj)
    {
        if (obj.Model is IInputPort && obj.Model.Property?.GetEngineProperty() is { } and not IExpressionProperty)
            return;
        if (obj.Model is IListPort)
        {
            InitListNodePortPoints(obj);
        }
        else
        {
            InitSingleNodePortPoint(obj);
        }
    }

    private void InitSingleNodePortPoint(NodePortViewModel obj)
    {
        portPt = new NodePortPoint()
        {
            Brush = obj.Color,
            [!NodePortPoint.IsConnectedProperty] = obj.IsConnected.ToBinding(),
            VerticalAlignment = VerticalAlignment.Top
        };
        portPt.ConnectRequested += OnNodePortPointConnectRequested;

        if (obj is InputPortViewModel input)
        {
            Grid.SetColumn(portPt, 0);
            portPt.Margin = new Thickness(ProvidedEditor == null ? -6 : 0, PortY - PointRadius, 0, 0);
            portPt.Bind(IsEnabledProperty, input.CanConnect
                .CombineLatest(input.IsConnected, obj.GraphNodeViewModel.CanEdit,
                    (canConnect, connected, editable) => editable && (canConnect || connected)).ToBinding())
                .DisposeWith(_disposables);
        }
        else
        {
            Grid.SetColumn(portPt, 2);
            portPt.Margin = new Thickness(6, PortY - PointRadius, 0, 0);
            BindCanEdit(portPt, obj);
        }

        AddContextFlyout(obj, portPt);
        if (ProvidedEditor != null)
        {
            portPt.DataContext = obj;
            portPt.Margin = default;
            portPt.HorizontalAlignment = HorizontalAlignment.Left;
            _nodeView?.AttachNestedPort(portPt);
        }
        else
        {
            grid.Children.Add(portPt);
        }
    }

    private void InitListNodePortPoints(NodePortViewModel obj)
    {
        _listNodePortPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2
        };

        double inset = PortY - PointRadius;
        if (obj is InputPortViewModel)
        {
            Grid.SetColumn(_listNodePortPanel, 0);
            _listNodePortPanel.Margin = new Thickness(-6, inset, 0, inset);
        }
        else
        {
            Grid.SetColumn(_listNodePortPanel, 2);
            _listNodePortPanel.Margin = new Thickness(6, inset, 0, inset);
        }

        var placeholder = new NodePortPoint
        {
            Brush = obj.Color,
            IsConnected = false,
        };
        placeholder.ConnectRequested += OnNodePortPointConnectRequested;
        BindCanEdit(placeholder, obj);
        AddContextFlyout(obj, placeholder);
        _listNodePortPanel.Children.Add(placeholder);

        obj.Connections.ForEachItem(
            (index, connVM) =>
            {
                var portPt = new NodePortPoint
                {
                    Brush = obj.Color,
                    IsConnected = true,
                    Tag = connVM,
                };
                Interaction.GetBehaviors(portPt).Add(new ListPortDragBehavior());
                BindCanEdit(portPt, obj);
                _listNodePortPanel.Children.Insert(index, portPt);
                Dispatcher.UIThread.Post(UpdateNodePortPosition, DispatcherPriority.Background);
            },
            (index, connVM) =>
            {
                if (index < _listNodePortPanel.Children.Count - 1)
                {
                    _listNodePortPanel.Children.RemoveAt(index);
                }
                Dispatcher.UIThread.Post(UpdateNodePortPosition, DispatcherPriority.Background);
            },
            () =>
            {
                while (_listNodePortPanel.Children.Count > 1)
                {
                    _listNodePortPanel.Children.RemoveAt(0);
                }
            })
        .DisposeWith(_disposables);

        grid.Children.Add(_listNodePortPanel);
    }

    // A disabled port point takes no drag, double click or menu, each of which edits the graph.
    private void BindCanEdit(NodePortPoint portPt, NodePortViewModel obj)
        => portPt.Bind(IsEnabledProperty, obj.GraphNodeViewModel.CanEdit.ToBinding()).DisposeWith(_disposables);

    private void AddContextFlyout(NodePortViewModel obj, NodePortPoint portPt)
    {
        var list = new List<FAMenuFlyoutItem>()
        {
            new FAMenuFlyoutItem()
            {
                Text = Strings.Disconnect,
                Command = new ReactiveCommand()
                    .WithSubscribe(obj.DisconnectAll)
            }
        };

        if (obj.Model is IDynamicPort)
        {
            list.Add(new FAMenuFlyoutItem()
            {
                Text = Strings.Remove,
                Command = new ReactiveCommand()
                    .WithSubscribe(obj.Remove)
            });

            list.Add(new FAMenuFlyoutItem()
            {
                Text = Strings.RenameMenu,
                Command = new ReactiveCommand().WithSubscribe(RenameClick),
                IconSource = new FluentIconSource
                {
                    Icon = Icon.Rename
                }
            });
        }

        var flyout = new FAMenuFlyout();
        foreach (var item in list) flyout.Items.Add(item);
        portPt.ContextFlyout = flyout;
    }

    private void RenameClick()
    {
        if (DataContext is NodePortViewModel viewModel)
        {
            var flyout = new RenameFlyout()
            {
                Text = viewModel.Model?.Name.Value
            };

            flyout.Confirmed += OnNameConfirmed;

            flyout.ShowAt(this);
        }
    }

    private void OnNameConfirmed(object? sender, string? e)
    {
        if (sender is RenameFlyout flyout
            && DataContext is NodePortViewModel viewModel)
        {
            flyout.Confirmed -= OnNameConfirmed;
            viewModel.UpdateName(e);
        }
    }

    private void InitEditor(NodeMemberViewModel obj)
    {
        if (ProvidedEditor is { } provided)
        {
            Classes.Add("nested");
            // Nested connectors live in the node overlay. The embedded editor already owns its
            // normal horizontal insets, so it does not need another pair of socket columns.
            grid.ColumnDefinitions[0].Width = new GridLength(0);
            grid.ColumnDefinitions[2].Width = new GridLength(0);
            _editor = provided;
            Grid.SetColumn(provided, 1);
        }
        else if (obj.PropertyEditorContext is { } propContext)
        {
            PropertyEditorHost.TryCreateControl(propContext, PropertyEditorSurface.Node, out Control? control1);
            // The port can have a name of its own.
            FieldIn(control1)?.Bind(PropertyEditor.HeaderProperty, obj.Name.ToBinding()).DisposeWith(_disposables);
            if (control1 != null)
            {
                control1.DataContext = obj.PropertyEditorContext;
            }

            // Without a control, as when the extension's code failed, the port shows its label.
            _editor = control1;
            if (_editor != null)
                Grid.SetColumn(_editor, 1);
        }

        if (obj.Model != null)
        {
            _label = new TrimmedTextBlock
            {
                Margin = obj is OutputPortViewModel ? new Thickness(0, 0, ValueInset, 0) : new Thickness(FieldLayout.NodeTextInset, 0, 0, 0),
                HorizontalAlignment = obj is OutputPortViewModel
                    ? HorizontalAlignment.Right
                    : HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            TrimmedTextBlock label = _label;
            label.Bind(TextBlock.TextProperty, obj.Name.ToBinding()).DisposeWith(_disposables);
            // Beside the first port when a list has more of them.
            _name = new Panel { Height = _editor is null ? NameHeight : FieldHeight, VerticalAlignment = VerticalAlignment.Top, Children = { label } };

            void UpdateHoverInfo()
            {
                INodeMember member = obj.Model;
                IPropertyAdapter? property = member.Property;
                string? description = member.Display.Value?.GetDescription();
                if (string.IsNullOrWhiteSpace(description)) description = property?.Description;
                label.Description = PropertyHoverInfoFormatter.Format(
                    member.AssociatedType ?? property?.PropertyType, description, property?.GetAttributes());
            }

            UpdateHoverInfo();
            if (obj.Model is NodeMember nodeMember)
            {
                nodeMember.Display.GetObservable().Skip(1)
                    .Subscribe(_ => UpdateHoverInfo())
                    .DisposeWith(_disposables);
            }

            Grid.SetColumn(_name, 1);
        }
        else if (obj is NodePortViewModel { Hint: { } hint })
        {
            var text = new TextBlock
            {
                Margin = new Thickness(FieldLayout.NodeTextInset, 0, ValueInset, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                [!TextBlock.TextProperty] = hint.ToBinding(),
                [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush"),
            };
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
        }

        if (obj is NodePortViewModel)
            grid.MinHeight = _editor is null ? NameHeight : FieldHeight;
    }

    private void OnDataContextAttached(NodeMemberViewModel obj)
    {
        if (obj is NodeMonitorViewModel monitorObj)
        {
            InitMonitorContent(monitorObj);
            return;
        }

        InitEditor(obj);

        if (obj is NodePortViewModel portObj)
        {
            InitNodePortPoint(portObj);

            // The element panel hides these as well, but a wire always has a port to end at.
            if ((((ProvidedEditor?.DataContext ?? portObj.PropertyEditorContext) as IOptionalEditor)?.HasContent
                    ?? (portObj as IOptionalEditor)?.HasContent) is { } hasContentNow)
            {
                hasContentNow.CombineLatest(portObj.IsConnected, (hasContent, isConnected) => hasContent || isConnected)
                    .ObserveOnUIDispatcher()
                    .Subscribe(isShown => IsVisible = isShown)
                    .DisposeWith(_disposables);
            }

            portObj.IsConnected
                .ObserveOnUIDispatcher()
                .Subscribe(OnIsConnectedChanged)
                .DisposeWith(_disposables);
        }
        else if (_name != null)
        {
            grid.Children.Add(_editor ?? _name);
        }
    }

    private void InitMonitorContent(NodeMonitorViewModel monitorObj)
    {
        switch (monitorObj.Model?.ContentKind)
        {
            case NodeMonitorContentKind.Text:
                {
                    SelectableTextBlock textBlock = CreateMonitorText(monitorObj);
                    Grid.SetColumn(textBlock, 1);
                    grid.Children.Add(textBlock);
                    break;
                }
            case NodeMonitorContentKind.Image:
                {
                    BitmapView bitmapView = CreateMonitorImage(monitorObj);
                    Grid.SetColumn(bitmapView, 1);
                    grid.Children.Add(bitmapView);
                    break;
                }
        }
    }

    private SelectableTextBlock CreateMonitorText(NodeMonitorViewModel monitorObj)
    {
        var textBlock = new SelectableTextBlock
        {
            FontFamily = new Avalonia.Media.FontFamily("Cascadia Mono, Consolas, monospace"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        textBlock.Bind(TextBlock.TextProperty, monitorObj.DisplayText.ToBinding())
            .DisposeWith(_disposables);
        return textBlock;
    }

    private BitmapView CreateMonitorImage(NodeMonitorViewModel monitorObj)
    {
        var bitmapView = new BitmapView
        {
            MaxHeight = 200,
            MaxWidth = 200,
            Stretch = Avalonia.Media.Stretch.Uniform,
            Source = monitorObj.DisplayBitmap
        };

        void OnImageInvalidated(object? sender, EventArgs e)
        {
            bitmapView.Source = monitorObj.DisplayBitmap;
            bitmapView.InvalidateVisual();
        }

        if (monitorObj.GraphNode is PreviewNode)
        {
            // A docked tab can stay attached while an ancestor hides it.
            var visibility = new SerialDisposable().DisposeWith(_disposables);
            bitmapView.AttachedToVisualTree += (_, _) =>
            {
                var viewer = new SerialDisposable();
                var subscription = bitmapView.GetSelfAndVisualAncestors()
                    .Select(v => v.GetObservable(IsVisibleProperty))
                    .CombineLatest(values => values.All(visible => visible))
                    .DistinctUntilChanged()
                    .Subscribe(shown => viewer.Disposable = shown ? monitorObj.ShowPreview() : null);
                visibility.Disposable = new CompositeDisposable(subscription, viewer);
            };
            bitmapView.DetachedFromVisualTree += (_, _) => visibility.Disposable = null;
        }

        monitorObj.ImageInvalidated += OnImageInvalidated;
        Disposable.Create(() =>
            {
                monitorObj.ImageInvalidated -= OnImageInvalidated;
                bitmapView.Source = null;
            })
            .DisposeWith(_disposables);

        return bitmapView;
    }

    private void OnIsConnectedChanged(bool obj)
    {
        if (_name != null)
        {
            grid.Children.Remove(_name);
            if (_editor != null)
                grid.Children.Remove(_editor);

            if (obj && DataContext is InputPortViewModel)
            {
                grid.Children.Add(_name);
            }
            else
            {
                grid.Children.Add(_editor ?? _name);
            }
        }
    }

    private void OnNodePortPointConnectRequested(object? sender, NodePortConnectRequestedEventArgs e)
    {
        if (DataContext is NodePortViewModel viewModel)
        {
            e.IsConnected = viewModel.TryConnect(e.Target);
        }
    }
}
