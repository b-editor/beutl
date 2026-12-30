using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Views;

// The frames of a project on another computer and what plays them, below what there is to say about that computer. It works as the preview of the
// editor, without what edits.
internal sealed partial class OtherProjectPreview : UserControl
{
    // A press that moves further than this is not a click.
    private const double ClickSlop = 4;

    private static readonly Thickness s_playerMargin = new(4, 4, 4, 1);
    private static readonly Cursor s_hiddenCursor = new(StandardCursorType.None);

    private readonly CompositeDisposable _subscriptions = [];
    private IDisposable? _listHold;
    private Point? _pressedAt;

    public OtherProjectPreview()
    {
        InitializeComponent();
        Player.TemplateApplied += (_, e) =>
        {
            PlayerView.ShowShortcutsInToolTips(e.NameScope);
            TimeDisplayFormatMenu.Attach(e.NameScope.Find<Control>("PART_TimePanel"), () => Playback?.TimeDisplayFormat);
        };
        Player.CurrentTimeSubmitted += OnTimeSubmitted;
        Player.GetObservable(Player.IsFooterRevealedProperty).Subscribe(_ => UpdateCursor());
        FrameOnlyButton.Click += (_, _) => ToggleFrameOnly();
        ToolTip.SetTip(FrameOnlyButton, FrameOnlyName);
        ToolTip.AddToolTipOpeningHandler(FrameOnlyButton, (_, _) => ToolTip.SetTip(
            FrameOnlyButton, PlayerView.FormatToolTip(FrameOnlyName, SceneEditorExtension.TogglePreviewFrameOnlyCommandId)));
        // The open list lies outside of the bar, which the pointer over it would hide.
        ResolutionBox.DropDownOpened += (_, _) => _listHold ??= Player.HoldFooterRevealed();
        ResolutionBox.DropDownClosed += (_, _) =>
        {
            _listHold?.Dispose();
            _listHold = null;
        };
        // Those of the player's keys too, which show the bar for a moment.
        AddHandler(KeyDownEvent, OnAnyKeyDown, handledEventsToo: true);
    }

    private OtherProjectPlayback? Playback => (DataContext as OtherProjectViewModel)?.Playback;

    private bool IsFrameOnly => Playback is { IsFrameOnly.Value: true };

    // What the button does.
    private string FrameOnlyName => IsFrameOnly ? Strings.ExitPreviewFrameOnly : Strings.PreviewFrameOnly;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _subscriptions.Clear();
        if (Playback is not { } playback) return;

        _subscriptions.Add(playback.IsFrameOnly.Subscribe(ApplyFrameOnly));
        _subscriptions.Add(playback.IsPlaying.Subscribe(_ => UpdateCursor()));
        playback.TimeEditRequested += Player.BeginEditCurrentTime;
        _subscriptions.Add(Disposable.Create(() => playback.TimeEditRequested -= Player.BeginEditCurrentTime));
    }

    private void OnActionClick(object? sender, RoutedEventArgs e) => (DataContext as OtherProjectViewModel)?.Notice.Value?.Action?.Invoke();

    private void OnTimeSubmitted(object? sender, TimecodeSubmittedEventArgs e)
    {
        if (Playback is not { } playback)
        {
            e.Reject(MessageStrings.UnexpectedError);
        }
        else if (!playback.TryParseTimecode(e.Input, out MediaTime target, out GotoTimecodeError error))
        {
            e.Reject(PlayerViewModel.GetTimecodeErrorMessage(error));
        }
        else
        {
            e.Accept();
            playback.CurrentTime.Value = target;
        }
    }

    // ---- the frame alone, for watching

    private void ToggleFrameOnly()
    {
        if (Playback is { } playback) playback.IsFrameOnly.Value = !playback.IsFrameOnly.Value;
    }

    private void ApplyFrameOnly(bool isFrameOnly)
    {
        // The button keeps a focus that Space would press again.
        if (IsKeyboardFocusWithin) Viewport.Focus();
        _pressedAt = null;
        Player.Margin = isFrameOnly ? default : s_playerMargin;
        // Black around the frame, as a player shows it.
        Viewport.Background = isFrameOnly ? Brushes.Black : Brushes.Transparent;
        Outline.BoxShadow = isFrameOnly ? default : BoxShadows.Parse("0 0 0 1 #60808080");
        FrameOnlyIcon.Icon = isFrameOnly ? Icon.FullScreenMinimize : Icon.FullScreenMaximize;
        AutomationProperties.SetName(FrameOnlyButton, FrameOnlyName);
        UpdateCursor();
    }

    // The pointer goes with the bar while the frames play.
    private void UpdateCursor()
        => Player.Cursor = Playback is { IsFrameOnly.Value: true, IsPlaying.Value: true } && !Player.IsFooterRevealed ? s_hiddenCursor : null;

    private void OnAnyKeyDown(object? sender, KeyEventArgs e)
    {
        if (Playback is not { IsFrameOnly.Value: true } playback) return;

        if (!e.Handled && e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            playback.IsFrameOnly.Value = false;
            e.Handled = true;
        }
        else if (!KeyGestureHelper.IsModifierKey(e.Key))
        {
            Player.RevealFooter();
        }
    }

    private void OnViewportPressed(object? sender, PointerPressedEventArgs e)
    {
        Viewport.Focus(NavigationMethod.Pointer, e.KeyModifiers);
        _pressedAt = IsFrameOnly && e.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed ? e.GetPosition(Viewport) : null;
    }

    // A click plays or pauses.
    private void OnViewportReleased(object? sender, PointerReleasedEventArgs e)
    {
        Point? start = _pressedAt;
        _pressedAt = null;
        if (start is not { } at || e.InitialPressMouseButton != MouseButton.Left) return;

        Point way = e.GetPosition(Viewport) - at;
        if (Math.Abs(way.X) <= ClickSlop && Math.Abs(way.Y) <= ClickSlop) Playback?.TogglePlaying();
    }
}
