using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Services.PrimitiveImpls;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.TimelineTab.Views;

// What a layer header shows, from the handle alone to every control.
public enum LayerHeaderLayout
{
    HandleOnly,
    Name,
    Toggles,
    Full,
}

public sealed partial class LayerHeader : UserControl
{
    // The narrowest header that fits each layout: the 14 px handle, the four 25 px toggles, the 54 px color button,
    // and room for about ten characters of the name.
    internal const double NameMinWidth = 80;
    internal const double TogglesMinWidth = 194;
    internal const double FullMinWidth = 248;

    public static readonly DirectProperty<LayerHeader, double> PositionYProperty
        = AvaloniaProperty.RegisterDirect<LayerHeader, double>(
            nameof(PositionY),
            o => o.PositionY,
            (o, v) => o.PositionY = v);

    private bool _pressed;
    private TimelineTabView? _timeline;
    private Point _startRel;
    private Point _start;
    private Element[] _elements = [];
    private int _newLayer;
    private double _positionY;
    private DragSession? _drag;
    private readonly FlyoutBase? _handleMenu;

    public LayerHeader()
    {
        InitializeComponent();
        _handleMenu = border.ContextFlyout;
        border.ContextFlyout = null;
        // A single-line text box marks Enter handled, so the name box takes it on the way down.
        NameTextBox.AddHandler(KeyDownEvent, NameTextBox_KeyDown, RoutingStrategies.Tunnel);
    }

    public double PositionY
    {
        get => _positionY;
        set
        {
            if (SetAndRaise(PositionYProperty, ref _positionY, value))
            {
                OnPositionYChanged();
            }
        }
    }

    private LayerHeaderViewModel ViewModel => (LayerHeaderViewModel)DataContext!;

    internal LayerHeaderLayout HeaderLayout { get; private set; } = LayerHeaderLayout.Full;

    internal static LayerHeaderLayout GetLayout(double width) => width switch
    {
        >= FullMinWidth => LayerHeaderLayout.Full,
        >= TogglesMinWidth => LayerHeaderLayout.Toggles,
        >= NameMinWidth => LayerHeaderLayout.Name,
        _ => LayerHeaderLayout.HandleOnly,
    };

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyLayout(GetLayout(e.NewSize.Width));
    }

    // The color goes first, then the toggles, then the name; the handle's right-click menu offers what is hidden.
    private void ApplyLayout(LayerHeaderLayout layout)
    {
        if (HeaderLayout == layout) return;

        HeaderLayout = layout;
        NameTextBox.IsVisible = layout >= LayerHeaderLayout.Name;
        TogglePanel.IsVisible = layout >= LayerHeaderLayout.Toggles;
        ColorButton.IsVisible = layout == LayerHeaderLayout.Full;
        border.ContextFlyout = layout == LayerHeaderLayout.Full ? null : _handleMenu;
    }

    private void HandleMenu_Opening(object? sender, EventArgs e)
    {
        if (DataContext is not LayerHeaderViewModel vm) return;

        bool rename = !NameTextBox.IsVisible;
        bool toggles = !TogglePanel.IsVisible;
        bool color = !ColorButton.IsVisible;
        RenameMenuItem.IsVisible = rename;
        RenameMenuItem.InputGesture = GetCommandGestureExtension.GetKeyGesture(typeof(TimelineTabExtension), TimelineTabExtension.RenameCommandId);
        RenameSeparator.IsVisible = rename && (toggles || color);
        LockMenuItem.IsVisible = toggles;
        VideoMenuItem.IsVisible = toggles;
        AudioMenuItem.IsVisible = toggles;
        SoloMenuItem.IsVisible = toggles;
        ToggleSeparator.IsVisible = toggles && color;
        ColorMenuItem.IsVisible = color;

        // A check reads as "on", so video and audio are checked while they play.
        LockMenuItem.IsChecked = vm.IsLocked.Value;
        VideoMenuItem.IsChecked = !vm.IsVideoMuted.Value;
        AudioMenuItem.IsChecked = !vm.IsAudioMuted.Value;
        SoloMenuItem.IsChecked = vm.IsSolo.Value;
    }

    // The key that renames an element renames the layer while its header has the focus, as after a click on the handle.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Source is not Visual source || e.Source is TextBox
            || source.FindAncestorOfType<InlineAnimationLayerHeader>(includeSelf: true) is not null
            || AppHelper.GetContextCommandManager?.Invoke()?.GetDefinitions<TimelineTabExtension>()
                .FirstOrDefault(entry => entry.Definition.Id == TimelineTabExtension.RenameCommandId) is not { } rename
            || !ContextCommandManager.Matches(rename, e))
        {
            return;
        }

        e.Handled = true;
        StartRename();
    }

    private void StartRename()
    {
        if (!NameTextBox.IsVisible)
        {
            ShowRenameFlyout();
            return;
        }

        NameTextBox.Focus();
        NameTextBox.SelectAll();
    }

    private void RenameMenuItem_Click(object? sender, RoutedEventArgs e) => ShowRenameFlyout();

    private void ShowRenameFlyout()
    {
        if (DataContext is not LayerHeaderViewModel vm) return;

        var flyout = new RenameFlyout(selectsName: true) { Text = vm.Name.Value };
        flyout.Confirmed += (_, text) =>
        {
            if (DataContext == vm)
                vm.Rename(text);
        };
        flyout.ShowAt(border);
    }

    private void ColorMenuItem_Click(object? sender, RoutedEventArgs e) => ColorButton.OpenPicker(border);

    protected override void OnAttachedToLogicalTree(Avalonia.LogicalTree.LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        _timeline = null;
    }

    protected override void OnDetachedFromLogicalTree(Avalonia.LogicalTree.LogicalTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromLogicalTree(e);
        _timeline = null;
    }

    private TimelineTabView? GetOrFindTimeline()
    {
        return _timeline ??= this.FindLogicalAncestorOfType<TimelineTabView>();
    }

    private void Border_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed && GetOrFindTimeline() is { } timeline)
        {
            LayerHeaderViewModel vm = ViewModel;
            if (_drag is null)
            {
                // The first move opens the DragSession; null means another gesture holds history.
                _drag = DragSession.Begin(vm.Timeline.EditorContext, border, CommandNames.MoveLayer, ConfirmDrag, CancelDrag);
                if (_drag is null)
                {
                    CancelDrag();
                    return;
                }

                Scene scene = vm.Timeline.Scene;
                _elements = scene.Children
                    .Where(i => i.ZIndex.Value == vm.Number && !scene.IsElementLocked(i))
                    .ToArray();
            }

            Point position = e.GetPosition(timeline.TimelinePanel);
            var newMargin = new Thickness(0, Math.Max(position.Y - _startRel.Y, 0), 0, 0);

            _newLayer = ViewModel.Timeline.ToLayerNumber(newMargin);

            if (position.Y >= 0)
            {
                vm.PosY.Value = position.Y - _start.Y;
            }
            // Only the clips on screen follow the drag. Scrolling can bring more of them in along the way.
            timeline.RealizeClipsInView(_elements);
            foreach (Element item in _elements)
            {
                if (vm.Timeline.FindViewModelFor(item) is { } realized)
                    realized.Margin.Value = newMargin;
            }

            foreach (ElementViewModel tail in vm.Timeline.FindTailsOf(_elements))
                tail.Margin.Value = new Thickness(0, newMargin.Top + tail.TailOffset, 0, 0);

            e.Handled = true;
        }
    }

    private void Border_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // _pressed is only set on a left-button drag start; guard against right-click /
        // single-click reaching here and triggering an accidental MoveLayer to ZIndex 0.
        if (!_pressed) return;

        if (_drag is { } drag)
            drag.Confirm();
        else
            ConfirmDrag();
    }

    // A drag in progress confirms through its DragSession; a press that never moved has nothing to keep.
    private void Border_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_pressed && _drag is null)
            CancelDrag();
    }

    // Escape and Undo put the header and the clips on its row back.
    private void CancelDrag()
    {
        _drag = null;
        _pressed = false;
        Element[] directElements = _elements;
        _elements = [];
        if (DataContext is LayerHeaderViewModel vm)
            RestoreDraggedRows(vm, directElements);
    }

    // Release, capture loss, playback start and detach move the layer to the row the drag reached.
    private void ConfirmDrag()
    {
        _drag = null;
        _pressed = false;
        int newLayerNum = _newLayer;
        Element[] directElements = _elements;
        _elements = [];
        if (DataContext is not LayerHeaderViewModel vm)
            return;

        // A drop on the row the drag started from moves nothing, so the header and the clips that followed it go back.
        if (newLayerNum == vm.Number)
        {
            RestoreDraggedRows(vm, directElements);
            return;
        }

        LayerMovePlan plan = vm.MoveTo(newLayerNum, directElements);

        // A lock-blocked move returns IsNoop without writing the model; snap the
        // dragged header back rather than syncing the UI to an unmoved drop row.
        // PointerMoved already parked the clip views at the drop row, so restore
        // their margins to the (unchanged) model rows too.
        if (plan.IsNoop)
        {
            RestoreDraggedRows(vm, directElements);
            return;
        }

        // The headers stay on their rows and follow the TimelineLayer models the service moved, as they do on undo
        // and redo; only the clip views animate to their new rows.
        foreach (Element item in directElements)
        {
            vm.Timeline.FindViewModelFor(item)?.AnimationRequest(plan.New);
        }

        foreach (Element shifted in plan.ShiftedElements)
        {
            ElementViewModel? shiftedVm = vm.Timeline.FindViewModelFor(shifted);
            shiftedVm?.AnimationRequest(shifted.ZIndex.Value);
        }
    }

    private static void RestoreDraggedRows(LayerHeaderViewModel vm, Element[] directElements)
    {
        vm.PosY.Value = 0;
        foreach (Element item in directElements)
        {
            if (vm.Timeline.FindViewModelFor(item) is { } realized)
                realized.Margin.Value = new Thickness(0, realized.GetTop(), 0, 0);
        }

        foreach (ElementViewModel tail in vm.Timeline.FindTailsOf(directElements))
            tail.Margin.Value = new Thickness(0, tail.GetTop(), 0, 0);
    }

    private void Border_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(border);
        if (point.Properties.IsLeftButtonPressed
            && !ViewModel.IsLocked.Value
            && GetOrFindTimeline() is { } timeline)
        {
            // The press need not take the focus from a name box, and a drag changes the layer each row holds, so a
            // name still being typed is saved now, on the layer it was typed for, not when the box loses the focus.
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox focused
                && focused.FindLogicalAncestorOfType<LayerHeader>() is { } editing
                && editing.NameTextBox == focused)
            {
                editing.CommitName();
            }

            _pressed = true;
            _newLayer = ViewModel.Number;
            _startRel = point.Position;
            _start = e.GetCurrentPoint(timeline.TimelinePanel).Position;
        }
    }

    private void OnPositionYChanged()
    {
        if (RenderTransform is not TranslateTransform translate)
        {
            translate = new TranslateTransform();
            RenderTransform = translate;
        }

        translate.Y = PositionY;
    }

    private void NameTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitName();
        }
        else if (e.Key == Key.Escape && DataContext is LayerHeaderViewModel viewModel)
        {
            // Leaving the box saves the name, so the old one is put back first.
            NameTextBox.SetCurrentValue(TextBox.TextProperty, viewModel.Name.Value);
            NameTextBox.SelectAll();
            e.Handled = true;
        }
    }

    private void NameTextBox_LostFocus(object? sender, RoutedEventArgs e) => CommitName();

    // Saves the name box's text as the name of the layer on this header's row. The box then shows the name the
    // layer holds, which differs from the text when the text was blank or only the row's number.
    private void CommitName()
    {
        if (DataContext is not LayerHeaderViewModel viewModel) return;

        viewModel.Rename(NameTextBox.Text);
        NameTextBox.SetCurrentValue(TextBox.TextProperty, viewModel.Name.Value);
    }

    private void OnColorConfirmed(SimpleColorPickerButton sender, (Color OldValue, Color NewValue) args)
    {
        if (DataContext is LayerHeaderViewModel viewModel)
        {
            viewModel.SetColor(args.NewValue);
        }
    }
}
