using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Xaml.Interactivity;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Language;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;

namespace Beutl.Editor.Components.TimelineTab.Views;

public partial class InlineAnimationLayer : UserControl
{
    public InlineAnimationLayer()
    {
        InitializeComponent();
        this.SubscribeDataContextChange<InlineAnimationLayerViewModel>(
            OnDataContextAttached,
            OnDataContextDetached);

        items.ContainerPrepared += OnMaterialized;
        items.ContainerClearing += OnDematerialized;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        // Before the menu of the row.
        AddHandler(ContextRequestedEvent, OnLineContextRequested, RoutingStrategies.Tunnel);
    }

    // Those of the list or the menu that is open, whose line stays marked.
    private KeyFrameEasings? _openEasings;

    // The list of easings that a line or the menu of a keyframe opened last.
    internal Flyout? EasingList { get; private set; }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not InlineAnimationLayerViewModel viewModel) return;

        if (viewModel.HandleDrop(e, e.GetPosition(this).X))
        {
            e.Handled = true;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (DataContext is not InlineAnimationLayerViewModel viewModel) return;

        if (viewModel.HandleDragOver(e))
        {
            e.Handled = true;
        }
    }

    private void KeyFrameMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not FAMenuFlyout { Target: { DataContext: InlineKeyFrameViewModel viewModel } } menu) return;

        KeyFrameEasings easings = viewModel.CreateEasings();
        bool canEdit = viewModel.Parent.IsEditable && easings.KeyFrames.Count > 0;
        KeyFrameEasings.ReplaceItems(menu, easings.CreateMenuItems(
            canEdit, () => ShowEasingList(easings, graph.Bounds.X + viewModel.Left.Value)));
        if (!canEdit) return;

        KeepMarked(easings);
        menu.Closed += OnClosed;

        void OnClosed(object? sender, EventArgs e)
        {
            menu.Closed -= OnClosed;
            if (ReferenceEquals(_openEasings, easings) && EasingList?.IsOpen != true) KeepMarked(null);
        }
    }

    private void OnLineContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (!e.TryGetPosition(this, out Point position) || FindLine(position, e.Source) is not { } line) return;

        e.Handled = true;
        ShowEasingList(line.CreateLineEasing(), position.X);
    }

    // Above or below the row, which is as high as the line.
    private void ShowEasingList(KeyFrameEasings easings, double x)
    {
        var toRow = (Vector)graph.Bounds.Position;
        Flyout list = easings.ShowList(this, new Rect(x, 0, 0, Bounds.Height),
            [.. easings.KeyFrames.SelectMany(graph.FindLine).Select(line => line.Select(point => point + toRow).ToArray())]);
        EasingList = list;
        if (!list.IsOpen) return;

        KeepMarked(easings);
        list.Closed += (_, _) =>
        {
            if (ReferenceEquals(_openEasings, easings)) KeepMarked(null);
        };
    }

    private void KeepMarked(KeyFrameEasings? easings)
    {
        _openEasings = easings;
        graph.MarkedLine = easings?.KeyFrames.FirstOrDefault();
    }

    // The keyframe that the line under the pointer goes to. A keyframe itself comes first.
    private InlineKeyFrameViewModel? FindLine(Point position, object? source)
        => source is not AvaloniaPath && DataContext is InlineAnimationLayerViewModel { IsEditable: true }
            ? graph.HitTestLine(position - graph.Bounds.Position)
            : null;

    private void OnMaterialized(object? sender, ContainerPreparedEventArgs e)
    {
        Interaction.GetBehaviors(e.Container).Add(new _DragBehavior());
    }

    private void OnDematerialized(object? sender, ContainerClearingEventArgs e)
    {
        Interaction.GetBehaviors(e.Container).Clear();
    }

    private void OnDataContextDetached(InlineAnimationLayerViewModel obj)
    {
        obj.AnimationRequested = null;
    }

    private void OnDataContextAttached(InlineAnimationLayerViewModel obj)
    {
        obj.AnimationRequested = async (margin, leftMargin, token) =>
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var animation1 = TimelineSettleAnimation.Create(
                    this,
                    [new Setter(MarginProperty, Margin)],
                    [new Setter(MarginProperty, margin)]);
                var animation2 = TimelineSettleAnimation.Create(
                    this,
                    [new Setter(MarginProperty, items.Margin)],
                    [new Setter(MarginProperty, leftMargin)]);

                Task task1 = animation1.RunAsync(this, token);
                Task task2 = animation2.RunAsync(items, token);
                await Task.WhenAll(task1, task2);
            });
        };
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (DataContext is not InlineAnimationLayerViewModel viewModel) return;
        Point point = e.GetPosition(this);
        viewModel.UpdatePointerPosition(point.X);
        if (_openEasings is null)
            graph.MarkedLine = e.Properties.IsLeftButtonPressed ? null : FindLine(point, e.Source)?.Model;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_openEasings is null) graph.MarkedLine = null;
    }

    private sealed class _DragBehavior : Behavior<Control>
    {
        private readonly TimelineSnapFeedback _snapFeedback = new();
        private bool _pressed;
        // Every move is measured from the press, so a key that snapped can come away again.
        private double _pressX;
        private double _pressLeft;
        private InlineKeyFrameViewModel[]? _items;
        private double[] _itemLefts = [];
        private TimelineTabViewModel? _timeline;
        private DragSession? _drag;

        protected override void OnAttached()
        {
            base.OnAttached();
            if (AssociatedObject is not InputElement ie) return;

            ie.PointerPressed += OnPointerPressed;
            ie.PointerReleased += OnPointerReleased;
            ie.PointerMoved += OnPointerMoved;
            ie.PointerCaptureLost += OnPointerCaptureLost;
        }

        protected override void OnDetaching()
        {
            base.OnDetaching();
            _drag?.Confirm();
            if (AssociatedObject is not InputElement ie) return;

            ie.PointerPressed -= OnPointerPressed;
            ie.PointerReleased -= OnPointerReleased;
            ie.PointerMoved -= OnPointerMoved;
            ie.PointerCaptureLost -= OnPointerCaptureLost;
        }

        private void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            if (AssociatedObject is not { DataContext: InlineKeyFrameViewModel viewModel } control) return;
            if (!_pressed) return;

            // The first move opens the DragSession; null means another gesture holds history.
            _drag ??= DragSession.Begin(
                viewModel.Timeline.EditorContext, control, CommandNames.MoveKeyFrame, ConfirmDrag, CancelDrag);
            if (_drag is null)
            {
                CancelDrag();
                return;
            }

            // The pressed key snaps in scene time, and the rest of a Shift drag moves with it.
            float scale = viewModel.Timeline.Options.Value.Scale;
            MediaTime origin = viewModel.TimeOrigin;
            double left = _pressLeft + e.GetPosition(control).X - _pressX;
            SnapResult snap = viewModel.SnapTime(
                origin + left.PixelToTime(scale), e.KeyModifiers.HasFlag(KeyModifiers.Alt));
            if (snap.DidSnap)
            {
                left = (snap.Time - origin).TimeToPixel(scale);
            }

            viewModel.Left.Value = left;
            if (_items != null)
            {
                for (int i = 0; i < _items.Length; i++)
                {
                    _items[i].Left.Value = _itemLefts[i] + left - _pressLeft;
                }
            }

            _snapFeedback.Update(viewModel.Timeline, control, snap.DidSnap ? snap.Time : null, scale, e.Timestamp);
            e.Handled = true;
        }

        private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (AssociatedObject is not { DataContext: InlineKeyFrameViewModel }) return;
            if (!_pressed) return;

            e.Handled = true;
            if (_drag is { } drag)
                drag.Confirm();
            else
                ConfirmDrag();
        }

        // A drag in progress confirms through its DragSession; a press that never moved has nothing to keep.
        private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (_pressed && _drag is null)
                CancelDrag();
        }

        // Escape, Undo and a clip locked during the drag put the keyframes back where the model has them.
        private void CancelDrag()
        {
            _drag = null;
            _pressed = false;
            InlineKeyFrameViewModel[]? items = _items;
            _items = null;
            ClearSnapFeedback();
            if (AssociatedObject is not { DataContext: InlineKeyFrameViewModel viewModel }) return;

            viewModel.RestoreVisualFromModel();
            if (items == null) return;
            foreach (InlineKeyFrameViewModel item in items)
            {
                item.RestoreVisualFromModel();
            }
        }

        // Release, capture loss, playback start and detach keep the keyframes where the drag reached.
        private void ConfirmDrag()
        {
            if (AssociatedObject is not { DataContext: InlineKeyFrameViewModel viewModel } || !viewModel.Parent.IsEditable)
            {
                CancelDrag();
                return;
            }

            _drag = null;
            _pressed = false;
            InlineKeyFrameViewModel[]? items = _items;
            _items = null;
            ClearSnapFeedback();
            if (items != null)
            {
                foreach (InlineKeyFrameViewModel item in items)
                {
                    item.ReflectModelKeyTime();
                }
                viewModel.ReflectModelKeyTime();
                viewModel.Timeline.EditorContext.GetRequiredService<HistoryManager>()
                    .Commit(CommandNames.MoveKeyFrame);
            }
            else
            {
                viewModel.UpdateKeyTime();
            }
        }

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (AssociatedObject is not { DataContext: InlineKeyFrameViewModel viewModel }) return;
            if (!viewModel.Parent.IsEditable) return;

            PointerPoint point = e.GetCurrentPoint(AssociatedObject);

            if (!point.Properties.IsLeftButtonPressed) return;

            _pressed = true;
            _pressX = point.Position.X;
            _pressLeft = viewModel.Left.Value;
            _timeline = viewModel.Timeline;
            e.Handled = true;

            // Shift takes the whole row along. Alt only turns snapping off, as in the timeline's other drags.
            _items = (e.KeyModifiers & ~KeyModifiers.Alt) == KeyModifiers.Shift
                ? viewModel.Parent.Items.Where(i => i != viewModel).ToArray()
                : null;
            _itemLefts = _items?.Select(i => i.Left.Value).ToArray() ?? [];
        }

        private void ClearSnapFeedback()
        {
            if (_timeline is { } timeline)
            {
                _snapFeedback.Clear(timeline);
            }

            _timeline = null;
        }
    }
}
