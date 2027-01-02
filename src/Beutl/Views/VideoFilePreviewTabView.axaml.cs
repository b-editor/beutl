using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Beutl.Api.Services;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Extensibility;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Views;

// The preview of a video file: the player of the editor's preview, without what edits.
internal sealed partial class VideoFilePreviewTabView : UserControl, IDisposable
{
    // A press that moves further than this is a drag.
    private const double DragThreshold = 5;

    private static readonly Thickness s_playerMargin = new(4, 4, 4, 1);
    private static readonly Cursor s_hiddenCursor = new(StandardCursorType.None);

    private readonly CompositeDisposable _subscriptions = [];
    private PlayerSeekBar? _bar;
    private PointerPressedEventArgs? _press;
    private bool _isEnterDown;

    public VideoFilePreviewTabView()
    {
        InitializeComponent();
        Focusable = true;
        Player.TemplateApplied += (_, e) =>
        {
            PlayerView.ShowShortcutsInToolTips(e.NameScope);
            TimeDisplayFormatMenu.Attach(e.NameScope.Find<Control>("PART_TimePanel"), () => Model?.TimeDisplayFormat);
            if (_bar is not null) _bar.RangeDragged -= OnRangeDragged;
            _bar = e.NameScope.Find<PlayerSeekBar>("PART_Slider");
            if (_bar is null) return;

            _bar.RangeDragged += OnRangeDragged;
            _bar.Range = Model?.Range.Value;
        };
        Player.CurrentTimeSubmitted += OnTimeSubmitted;
        Player.GetObservable(Player.IsFooterRevealedProperty).Subscribe(_ => UpdateCursor());
        Viewport.SizeChanged += (_, _) => FitFrames();
        ToolTip.SetTip(AddButton, $"{Strings.Add} ({new KeyGesture(Key.Enter).ToString("p", null)})");
        FrameOnlyButton.Click += (_, _) => ToggleFrameOnly();
        ToolTip.SetTip(FrameOnlyButton, FrameOnlyName);
        ToolTip.AddToolTipOpeningHandler(FrameOnlyButton, (_, _) => ToolTip.SetTip(
            FrameOnlyButton, PlayerView.FormatToolTip(FrameOnlyName, SceneEditorExtension.TogglePreviewFrameOnlyCommandId)));
        AddHandler(KeyUpEvent, (_, e) =>
        {
            if (e.Key == Key.Enter) _isEnterDown = false;
        }, handledEventsToo: true);
    }

    private VideoFilePreviewTabViewModel? Model => DataContext as VideoFilePreviewTabViewModel;

    private bool IsFrameOnly => Model is { IsFrameOnly.Value: true };

    // What the button does.
    private string FrameOnlyName => IsFrameOnly ? Strings.ExitPreviewFrameOnly : Strings.PreviewFrameOnly;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Detach();
        if (Model is not { } model) return;

        _subscriptions.Add(model.IsFrameOnly.Subscribe(ApplyFrameOnly));
        _subscriptions.Add(model.IsPlaying.Subscribe(_ => UpdateCursor()));
        _subscriptions.Add(model.Range.Subscribe(range =>
        {
            if (_bar is not null) _bar.Range = range;
        }));
        _subscriptions.Add(model.UseHdrPreview.GetObservable().ObserveOnUIDispatcher()
            .Subscribe(useHdr => Outline.Child = PreviewSurface.CreateImage(useHdr, "Frame.Value")));
        model.TimeEditRequested += Player.BeginEditCurrentTime;
        _subscriptions.Add(Disposable.Create(() => model.TimeEditRequested -= Player.BeginEditCurrentTime));
        FitFrames();
    }

    private void Detach()
    {
        _subscriptions.Clear();
        Outline.Child = null;
    }

    public void Dispose() => Detach();

    private void FitFrames()
    {
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        Model?.FitInto(new Beutl.Graphics.Size((float)(Viewport.Bounds.Width * scale), (float)(Viewport.Bounds.Height * scale)));
    }

    private void OnRangeDragged(bool isStart, double seconds) => Model?.Drag(isStart, seconds);

    private void OnTimeSubmitted(object? sender, TimecodeSubmittedEventArgs e)
    {
        if (Model is not { } model)
        {
            e.Reject(MessageStrings.UnexpectedError);
        }
        else if (!model.TryParseTimecode(e.Input, out MediaTime target, out GotoTimecodeError error))
        {
            e.Reject(PlayerViewModel.GetTimecodeErrorMessage(error));
        }
        else
        {
            e.Accept();
            model.CurrentTime.Value = target;
        }
    }

    // ---- the keys

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Model is not { } model) return;

        if (!e.Handled && !ContextCommandInput.IsFromTextInput(e) && FindCommand(model, e) is { } command)
        {
            command();
            e.Handled = true;
        }

        // Those of the player's keys too, which show the bar for a moment.
        if (IsFrameOnly && !KeyGestureHelper.IsModifierKey(e.Key)) Player.RevealFooter();
    }

    private Action? FindCommand(VideoFilePreviewTabViewModel model, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.None)
        {
            switch (e.Key)
            {
                case Key.I: return model.MarkStart;
                case Key.O: return model.MarkEnd;
                case Key.Enter:
                    // A key that is held down comes again and again.
                    bool isRepeat = _isEnterDown;
                    _isEnterDown = true;
                    return isRepeat ? static () => { } : Execute(model.Add);
                case Key.Escape when IsFrameOnly: return ToggleFrameOnly;
            }
        }

        // The keys of the editor, for what there is of it here.
        if (AppHelper.GetContextCommandManager?.Invoke() is not { } commands) return null;

        foreach (ContextCommandEntry entry in commands.GetDefinitions<SceneEditorExtension>())
        {
            if (ContextCommandManager.Matches(entry, e) && FindCommand(model, entry.Definition.Id) is { } command) return command;
        }

        return null;
    }

    private Action? FindCommand(VideoFilePreviewTabViewModel model, string id) => id switch
    {
        "editor.playPause" => model.TogglePlaying,
        "editor.next" => Execute(model.Next),
        "editor.previous" => Execute(model.Previous),
        "editor.seekStart" => Execute(model.Start),
        "editor.seekEnd" => Execute(model.End),
        "editor.toggleLoop" => () => model.IsLoopEnabled.Value = !model.IsLoopEnabled.Value,
        "editor.gotoTimecode" => model.RequestTimeEdit,
        SceneEditorExtension.TogglePreviewFrameOnlyCommandId => ToggleFrameOnly,
        // They would play the scene behind this tab.
        SceneEditorExtension.RenderAndPlayCommandId or "editor.shuttleForward" or "editor.shuttleForwardFine"
            or "editor.shuttleBackward" or "editor.shuttleBackwardFine" or "editor.shuttleStop" => static () => { }
        ,
        _ => null,
    };

    private static Action Execute(ReactiveCommandSlim command) => () =>
    {
        if (command.CanExecute()) command.Execute();
    };

    // ---- the frame alone, for watching

    private void ToggleFrameOnly()
    {
        if (Model is { } model) model.IsFrameOnly.Value = !model.IsFrameOnly.Value;
    }

    private void ApplyFrameOnly(bool isFrameOnly)
    {
        _press = null;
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
        => Player.Cursor = Model is { IsFrameOnly.Value: true, IsPlaying.Value: true } && !Player.IsFooterRevealed ? s_hiddenCursor : null;

    // ---- the pointer on the frame

    private void OnViewportPressed(object? sender, PointerPressedEventArgs e)
    {
        Viewport.Focus(NavigationMethod.Pointer, e.KeyModifiers);
        _press = e.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed ? e : null;
    }

    // The frame is dragged to the timeline as its file is from the file tab.
    private async void OnViewportMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || IsFrameOnly) return;

        if (!e.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed)
        {
            _press = null;
            return;
        }

        Point way = e.GetPosition(Viewport) - press.GetPosition(Viewport);
        if ((Math.Abs(way.X) <= DragThreshold && Math.Abs(way.Y) <= DragThreshold)
            || Model is not { IsLoaded.Value: true } model || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        _press = null;
        if (await top.StorageProvider.TryGetFileFromPathAsync(model.FilePath) is not { } file) return;

        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateFile(file));
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy);
    }

    // With the frame alone, a click plays or pauses.
    private void OnViewportReleased(object? sender, PointerReleasedEventArgs e)
    {
        PointerPressedEventArgs? press = _press;
        _press = null;
        if (press is null || !IsFrameOnly || e.InitialPressMouseButton != MouseButton.Left) return;

        Point way = e.GetPosition(Viewport) - press.GetPosition(Viewport);
        if (Math.Abs(way.X) <= DragThreshold && Math.Abs(way.Y) <= DragThreshold) Model?.TogglePlaying();
    }
}
