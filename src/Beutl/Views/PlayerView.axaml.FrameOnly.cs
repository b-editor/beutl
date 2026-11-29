using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using AvaPoint = Avalonia.Point;

namespace Beutl.Views;

// The frame-only view, for watching: the frame takes the whole tab, the playback bar lies over it while the pointer
// moves, and the frame takes no edits. A click plays or pauses, the wheel with Ctrl or Cmd zooms, and the middle
// button pans.
public partial class PlayerView
{
    // A press that moves further than this is not a click.
    private const double FrameOnlyClickSlop = 4;

    private static readonly Thickness s_playerMargin = new(4, 4, 4, 1);
    private static readonly Cursor s_hiddenCursor = new(StandardCursorType.None);

    private AvaPoint? _frameOnlyPressPosition;
    private IDisposable? _zoomDropDownHold;
    private IDisposable? _resolutionDropDownHold;

    internal bool IsFrameOnlyView => DataContext is PlayerViewModel { IsFrameOnlyView.Value: true };

    // Registered before the frame's other handlers, so that these take the frame's input first and keep it from them.
    private void SetupFrameOnlyInput()
    {
        framePanel.AddHandler(PointerPressedEvent, OnFrameOnlyPointerPressed, RoutingStrategies.Tunnel);
        framePanel.AddHandler(PointerMovedEvent, OnFrameOnlyPointerMoved, RoutingStrategies.Tunnel);
        framePanel.AddHandler(PointerReleasedEvent, OnFrameOnlyPointerReleased, RoutingStrategies.Tunnel);
    }

    private void SetupFrameOnlyControls()
    {
        frameOnlyButton.Click += (_, _) => (DataContext as PlayerViewModel)?.ToggleFrameOnlyView();
        // Written as the tip opens, because the button's action and the key map can change while the view lives.
        ToolTip.AddToolTipOpeningHandler(frameOnlyButton, (_, _) => ToolTip.SetTip(frameOnlyButton,
            FormatToolTip(FrameOnlyButtonName, SceneEditorExtension.TogglePreviewFrameOnlyCommandId)));

        // An open list lies outside the bar, and the pointer over it would leave the bar to hide.
        zoomComboBox.DropDownOpened += (_, _) => HoldFooter(ref _zoomDropDownHold);
        zoomComboBox.DropDownClosed += (_, _) => ReleaseFooter(ref _zoomDropDownHold);
        resolutionComboBox.DropDownOpened += (_, _) => HoldFooter(ref _resolutionDropDownHold);
        resolutionComboBox.DropDownClosed += (_, _) => ReleaseFooter(ref _resolutionDropDownHold);

        Player.GetObservable(Controls.Player.IsFooterRevealedProperty).Subscribe(_ => UpdateFrameOnlyCursor());
        // Handled keys too: the editor's commands take the keys, and the bar should still show what they did.
        AddHandler(KeyDownEvent, OnFrameOnlyKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    // What the button does: enter the view, or leave it.
    private string FrameOnlyButtonName => IsFrameOnlyView ? Strings.ExitPreviewFrameOnly : Strings.PreviewFrameOnly;

    private void HoldFooter(ref IDisposable? hold)
    {
        hold?.Dispose();
        hold = Player.HoldFooterRevealed();
    }

    private static void ReleaseFooter(ref IDisposable? hold)
    {
        hold?.Dispose();
        hold = null;
    }

    private void SubscribeFrameOnlyView(PlayerViewModel vm)
    {
        vm.IsFrameOnlyView
            .Subscribe(ApplyFrameOnlyView)
            .DisposeWith(_disposables);
        vm.IsPlaying
            .ObserveOnUIDispatcher()
            .Subscribe(_ => UpdateFrameOnlyCursor())
            .DisposeWith(_disposables);
    }

    private void ApplyFrameOnlyView(bool frameOnly)
    {
        // The rails hide with focus in them, and a hidden control's focus goes nowhere, which leaves the editor's keys
        // dead until a click. The bar's button keeps a focus that Space would press again. The frame stays, and takes
        // the focus first.
        if (IsKeyboardFocusWithin)
            framePanel.Focus();

        // An edit or a pan in progress ends with the view it started in.
        FinishEditingInteraction();
        EndTemporaryHand();
        _frameOnlyPressPosition = null;

        Player.IsFrameOnly = frameOnly;
        Player.Margin = frameOnly ? default : s_playerMargin;
        frameOnlyIcon.Icon = frameOnly ? FluentIcons.Common.Icon.FullScreenMinimize : FluentIcons.Common.Icon.FullScreenMaximize;
        AutomationProperties.SetName(frameOnlyButton, FrameOnlyButtonName);
        editingOverlays.IsVisible = !frameOnly;
        pathToolsHost.IsVisible = !frameOnly;
        DragDrop.SetAllowDrop(framePanel, !frameOnly);
        // Black around the frame, as a player shows it.
        previewViewport.Background = frameOnly ? Brushes.Black : null;
        UpdateFrameOutline(DataContext is PlayerViewModel vm ? vm.FrameMatrix.Value.M11 : 1);
        UpdateFrameOnlyCursor();
    }

    // The pointer goes with the bar while the frame plays, as a video player hides it.
    private void UpdateFrameOnlyCursor()
    {
        bool hide = DataContext is PlayerViewModel { IsFrameOnlyView.Value: true, IsPlaying.Value: true }
            && !Player.IsFooterRevealed;
        Player.Cursor = hide ? s_hiddenCursor : null;
    }

    private void OnFrameOnlyKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not PlayerViewModel { IsFrameOnlyView.Value: true } vm)
            return;

        if (!e.Handled && e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            vm.SetFrameOnlyView(false);
            e.Handled = true;
            return;
        }

        // A key that steps, seeks or plays shows the bar for a moment, so the time it reached can be read.
        if (e.Key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt
            or Key.RightAlt or Key.LWin or Key.RWin))
        {
            Player.RevealFooter();
        }
    }

    private void OnFrameOnlyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not PlayerViewModel { IsFrameOnlyView.Value: true } vm)
            return;

        PointerPoint point = e.GetCurrentPoint(framePanel);
        framePanel.Focus(NavigationMethod.Pointer, e.KeyModifiers);
        if (point.Properties.IsMiddleButtonPressed)
        {
            // The pan the editor's preview has on the middle button.
            _temporaryHandPlayer = vm;
            vm.BeginTemporaryHand();
            _mouseState = new MouseControlHand { ViewModel = vm, View = this };
            _mouseState.OnPressed(e);
        }
        else if (point.Properties.IsLeftButtonPressed)
        {
            _frameOnlyPressPosition = point.Position;
        }

        // A right press goes no further either. Its release still opens the frame's menu.
        e.Handled = true;
    }

    private void OnFrameOnlyPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!IsFrameOnlyView)
            return;

        _mouseState?.OnMoved(e);
        if (_frameOnlyPressPosition is { } start)
        {
            AvaPoint delta = e.GetPosition(framePanel) - start;
            if (Math.Abs(delta.X) > FrameOnlyClickSlop || Math.Abs(delta.Y) > FrameOnlyClickSlop)
                _frameOnlyPressPosition = null;
        }

        e.Handled = true;
    }

    private void OnFrameOnlyPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (DataContext is not PlayerViewModel { IsFrameOnlyView.Value: true } vm)
            return;

        _mouseState?.OnReleased(e);
        _mouseState = null;
        if (_temporaryHandPlayer is not null && !e.GetCurrentPoint(null).Properties.IsMiddleButtonPressed)
            EndTemporaryHand();
        // The pan leaves the hand, and the tool it gives back may be the hand already, which changes nothing to undo it.
        framePanel.Cursor = null;

        bool clicked = e.InitialPressMouseButton == MouseButton.Left && _frameOnlyPressPosition is not null;
        _frameOnlyPressPosition = null;
        if (clicked)
            PlayPauseFromFrame(vm);

        // The menu opens on an unhandled right release.
        if (e.InitialPressMouseButton != MouseButton.Right)
            e.Handled = true;
    }

    private async void PlayPauseFromFrame(PlayerViewModel vm)
    {
        try
        {
            if (vm.PlayPause.CanExecute())
                await vm.PlayPause.ExecuteAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to play or pause from a click on the frame-only preview.");
        }
    }

    // In the frame-only view the wheel only looks: with Ctrl or Cmd it zooms, and it pans a frame zoomed past fit.
    private bool HandleFrameOnlyWheel(PointerWheelEventArgs e, PlayerViewModel viewModel)
    {
        if (!viewModel.IsFrameOnlyView.Value)
            return false;

        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            ZoomFrameAtPointer(e, viewModel);
        else if (viewModel.FrameMatrix.Value != Graphics.Matrix.Identity)
            PanFrameByWheel(e, viewModel);

        e.Handled = true;
        return true;
    }
}
