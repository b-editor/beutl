using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.Narration;

// The bar of a recording at the bottom of the timeline: the microphone and how loud it is, and what can be done now.
internal sealed partial class NarrationBar : UserControl
{
    private readonly SerialDisposable _following = new();
    private InputElement? _keys;

    public NarrationBar()
    {
        InitializeComponent();
        Show(NarrationState.Off, NarrationProblem.None, isSilent: false);
    }

    private NarrationSession? Session => DataContext as NarrationSession;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _following.Disposable = Session is not { } session
            ? null
            : new CompositeDisposable(
                session.State.CombineLatest(session.Problem, session.IsSilent, static (state, problem, isSilent) => (state, problem, isSilent))
                    .Subscribe(now => Show(now.state, now.problem, now.isSilent)),
                session.Elapsed.Subscribe(ShowElapsed));
    }

    // While it records, the keys that stop it do nothing else, wherever the focus is in the window.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _keys = TopLevel.GetTopLevel(this);
        _keys?.AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        _keys?.AddHandler(KeyDownEvent, OnUnusedKeyDown, RoutingStrategies.Bubble);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _keys?.RemoveHandler(KeyDownEvent, OnWindowKeyDown);
        _keys?.RemoveHandler(KeyDownEvent, OnUnusedKeyDown);
        _keys = null;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || Session is not { } session) return;

        bool isBusy = session.State.Value is NarrationState.Counting or NarrationState.Recording;
        if (isBusy && e.Key is Key.Space or Key.Escape)
        {
            session.Stop();
            e.Handled = true;
        }
    }

    // Before a recording, Escape first ends whatever else it is for, such as a menu or a tool.
    private void OnUnusedKeyDown(object? sender, KeyEventArgs e)
    {
        if (e is not { Key: Key.Escape, KeyModifiers: KeyModifiers.None } || Session is not { State.Value: NarrationState.Ready } session) return;

        session.Close();
        e.Handled = true;
    }

    private void Show(NarrationState state, NarrationProblem problem, bool isSilent)
    {
        // What it showed last stays while it goes away.
        RevealMotion.SetIsShown(card, state != NarrationState.Off);
        if (state == NarrationState.Off) return;

        bool isReady = state == NarrationState.Ready, isRecording = state == NarrationState.Recording, works = problem == NarrationProblem.None;
        this.problem.IsVisible = !works;
        problemText.Text = problem == NarrationProblem.AccessDenied ? Strings.Narration_AccessDenied : Strings.Narration_NoMicrophone;
        settingsButton.IsVisible = problem == NarrationProblem.AccessDenied;
        running.IsVisible = isRecording;
        dot.Classes.Set("live", isRecording && !UiMotion.IsReduced(this));
        microphoneButton.IsVisible = works && !isRecording;
        microphoneButton.IsHitTestVisible = microphoneArrow.IsVisible = isReady;
        meter.IsVisible = works;
        silent.IsVisible = works && isSilent;
        recordButton.IsVisible = isReady && works;
        cancelButton.IsVisible = state == NarrationState.Counting;
        stopButton.IsVisible = isRecording;
        barActions.IsVisible = isReady;
        moreButton.IsVisible = works;
    }

    private void ShowElapsed(TimeSpan time)
        => elapsed.Text = string.Create(CultureInfo.CurrentCulture, $"{(int)time.TotalMinutes}:{time.Seconds:00}.{time.Milliseconds / 100}");

    private void RecordClick(object? sender, RoutedEventArgs e) => Session?.Record();

    private void StopClick(object? sender, RoutedEventArgs e) => Session?.Stop();

    private void CloseClick(object? sender, RoutedEventArgs e) => Session?.Close();

    private void OpenSettingsClick(object? sender, RoutedEventArgs e) => Session?.OpenAccessSettings();

    private void ShowMicrophonesClick(object? sender, RoutedEventArgs e)
    {
        if (Session is not { } session) return;

        ShowMenu(microphoneButton, session.Microphones.Value.Select(name => (name, name == session.Microphone.Value, (Action)(() => session.SelectMicrophone(name)))));
    }

    private void ShowMoreClick(object? sender, RoutedEventArgs e)
    {
        if (Session is not { } session) return;

        ShowMenu(moreButton,
        [
            (Strings.Narration_CountDown, session.CountsDown, () => session.CountsDown = !session.CountsDown),
            (Strings.Narration_MuteOthers, session.MutesOthers, () => session.MutesOthers = !session.MutesOthers),
        ]);
    }

    private static void ShowMenu(Control anchor, IEnumerable<(string Text, bool IsChecked, Action Run)> items)
    {
        var menu = new FAMenuFlyout { Placement = PlacementMode.TopEdgeAlignedLeft };
        foreach ((string text, bool isChecked, Action run) in items)
        {
            var item = new FAToggleMenuFlyoutItem { Text = text, IsChecked = isChecked };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }

        menu.ShowAt(anchor);
    }
}
