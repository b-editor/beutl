using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.BackgroundRemovalProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using AvaPoint = Avalonia.Point;
using Matrix = Beutl.Graphics.Matrix;

namespace Beutl.HeadlessUITests;

// Picking the subjects that stay, with clicks on the preview. The scene is 640 x 480 and the video 640 x 360, which fits it with 60
// pixels above and below. It has a disc at a quarter of its width and a box at three quarters, both half way down.
public sealed partial class ElementPanelTests
{
    private static readonly (float X, float Y) s_disc = (0.25f, 0.5f);
    private static readonly (float X, float Y) s_box = (0.75f, 0.5f);

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_switch_starts_picking_and_each_click_adds_a_subject_or_takes_away()
    {
        using var theme = new DarkBorderTheme();
        using var picking = await Picking.OpenAsync();
        await CaptureAsync(picking.Panel, "picking-off");

        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        Assert.Multiple(() =>
        {
            Assert.That(picking.Effect.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.Picked));
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Not.Null);
            Assert.That(PickButton(picking.Panel).IsEffectivelyVisible, Is.True);
            Assert.That(picking.Hint, Is.EqualTo(string.Format(
                GraphicsStrings.BackgroundRemoval_PickHint, OperatingSystem.IsMacOS() ? "⌥" : "Alt")));
        });
        await CaptureAsync(picking.Panel, "picking-on");
        picking.Capture("preview-picking");

        picking.Hover(s_disc.X, s_disc.Y);
        await picking.UntilAsync(() => picking.Overlay.Scene?.Hovered != null);
        picking.Capture("preview-hover");

        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        picking.Capture("preview-one-click");
        // Just off what was picked: what it picks by itself touches that, so it is the same subject.
        await picking.ClickAsync(0.36f, 0.5f, picks: 2);
        await picking.ClickAsync(s_box.X, s_box.Y, picks: 3);
        picking.Capture("preview-two-subjects");
        // A plain click on what is picked takes away, and so does one with Alt.
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 4);
        await picking.ClickAsync(s_box.X, s_box.Y, picks: 5, RawInputModifiers.Alt);
        picking.Capture("preview-taken-away");
        // With nothing under it there is nothing to take away.
        picking.Click(0.5f, 0.1f, RawInputModifiers.Alt);
        await picking.SettledAsync();

        BackgroundRemovalPick[] picks = [.. picking.Effect.Picks.Value];
        Assert.Multiple(() =>
        {
            Assert.That(picks.Select(pick => (pick.Subject, pick.Adds, pick.Frame)),
                Is.EqualTo(new[] { (0, true, 0), (0, true, 0), (1, true, 0), (0, false, 0), (1, false, 0) }));
            Assert.That(picks[0].X, Is.EqualTo(s_disc.X).Within(0.01));
            Assert.That(picks[0].Y, Is.EqualTo(s_disc.Y).Within(0.01));
            Assert.That(picking.Overlay.Dots.Select(dot => dot.Adds), Is.EqualTo(new[] { true, true, true, false, false }));
        });

        // Each click is one step of the history.
        for (int left = 4; left >= 0; left--)
        {
            picking.Editor.HistoryManager.Undo();
            Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(left));
            await picking.SettledAsync();
            await picking.UntilAsync(() => picking.Overlay.Dots.Count == left);
        }

        Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Not.Null, "Picking goes on while clicks are taken back.");
    }

    [AvaloniaTest]
    public async Task Enter_keeps_the_clicks_and_Escape_takes_back_those_of_this_picking()
    {
        using var picking = await Picking.OpenAsync();
        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        picking.Key(Key.Enter, PhysicalKey.Enter);
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
            Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));
        });
        await picking.UntilAsync(() => picking.Overlay.Scene == null);

        // The button starts again, on top of what was picked before.
        picking.PressButton();
        await picking.ShownAsync();
        await picking.ClickAsync(s_box.X, s_box.Y, picks: 2);
        picking.Key(Key.Escape, PhysicalKey.Escape);
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
            Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));
            Assert.That(picking.Effect.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.Picked));
        });

        // The word that is taken, and the button, end picking when they are pressed again.
        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
        picking.PressButton();
        await picking.ShownAsync();
        picking.PressButton();
        Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);

        // All of them again keeps the clicks for later.
        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        picking.PressSwitch(BackgroundRemovalSubjects.All);
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
            Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Playing_another_element_and_another_tool_end_picking_and_keep_the_clicks()
    {
        using var picking = await Picking.OpenAsync();
        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        PlayerViewModel player = picking.Editor.Player;

        player.SelectPreviewTool(PreviewTool.Crop);
        Assert.That(player.SubjectPicking.Value, Is.Null);

        picking.PressButton();
        await picking.ShownAsync();
        var selection = (IEditorSelection)picking.Editor.GetService(typeof(IEditorSelection))!;
        selection.SelectOnly([]);
        Assert.That(player.SubjectPicking.Value, Is.Null);
        selection.Select(picking.Panel.Element);

        // Started while the scene plays, picking pauses it and stays.
        player.IsPlaying.Value = true;
        player.StartPickingSubjects(picking.Effect);
        await picking.UntilAsync(() => !player.IsPlaying.Value);
        await picking.ShownAsync();
        Assert.That(player.SubjectPicking.Value, Is.Not.Null);
        player.IsPlaying.Value = true;
        Assert.That(player.SubjectPicking.Value, Is.Null);
        player.IsPlaying.Value = false;
        Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task A_click_that_the_model_has_yet_to_answer_is_kept_by_Enter_and_dropped_by_Escape()
    {
        using var picking = await Picking.OpenAsync();
        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        // The tracker is on its way, so the clicks wait for it.
        picking.Host.Models.TrackerState = MatteModelDownloadState.Downloading;
        SubjectPickingSession session = picking.Editor.Player.SubjectPicking.Value!;
        picking.Click(s_disc.X, s_disc.Y);
        picking.Key(Key.Enter, PhysicalKey.Enter);
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
            Assert.That(picking.Effect.Picks.Value, Is.Empty);
        });
        picking.Host.Models.TrackerState = MatteModelDownloadState.Ready;
        await picking.UntilAsync(() => session.Settled.IsCompleted);
        Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));

        picking.PressButton();
        await picking.ShownAsync();
        picking.Host.Models.TrackerState = MatteModelDownloadState.Downloading;
        session = picking.Editor.Player.SubjectPicking.Value!;
        picking.Click(s_box.X, s_box.Y);
        picking.Key(Key.Escape, PhysicalKey.Escape);
        picking.Host.Models.TrackerState = MatteModelDownloadState.Ready;
        await picking.UntilAsync(() => session.Settled.IsCompleted);
        Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_click_is_read_through_the_flip_the_turn_the_scale_and_the_crop_of_the_video()
    {
        using var theme = new DarkBorderTheme();
        // Filling a 640 x 480 frame scales the video by 4 / 3 and crops its sides. It is then made smaller, flipped and turned.
        const float Fit = 4f / 3f, Turn = MathF.PI / 7;
        Matrix transform = Matrix.CreateScale(-0.6f, 0.6f) * Matrix.CreateRotation(Turn);
        using var picking = await Picking.OpenAsync(video =>
        {
            video.FrameFit.Value = FrameFit.Fill;
            video.Transform.Value = new MatrixTransform(transform);
        });
        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();

        // The video is turned around its middle, which stays in the middle of the frame.
        AvaPoint Over(float u, float v)
        {
            var fromMiddle = new Graphics.Point((u - 0.5f) * 640 * Fit, (v - 0.5f) * 360 * Fit);
            Graphics.Point moved = transform.Transform(fromMiddle);
            return picking.AtFrame(320 + moved.X, 240 + moved.Y);
        }

        picking.ClickAt(Over(0.3f, 0.4f));
        await picking.UntilAsync(() => picking.Effect.Picks.Value.Count == 1);
        await picking.SettledAsync();
        picking.ClickAt(Over(0.8f, 0.7f));
        await picking.UntilAsync(() => picking.Effect.Picks.Value.Count == 2);
        await picking.SettledAsync();
        picking.Capture("preview-turned");

        BackgroundRemovalPick[] picks = [.. picking.Effect.Picks.Value];
        Assert.Multiple(() =>
        {
            Assert.That(picks[0].X, Is.EqualTo(0.3f).Within(0.005));
            Assert.That(picks[0].Y, Is.EqualTo(0.4f).Within(0.005));
            Assert.That(picks[1].X, Is.EqualTo(0.8f).Within(0.005));
            Assert.That(picks[1].Y, Is.EqualTo(0.7f).Within(0.005));
            // The dots are where the clicks were.
            AvaPoint dot = picking.InWindow(picking.Overlay.Dots[0].At);
            Assert.That(dot.X, Is.EqualTo(Over(0.3f, 0.4f).X).Within(1));
            Assert.That(dot.Y, Is.EqualTo(Over(0.3f, 0.4f).Y).Within(1));
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task Picking_goes_on_at_another_frame_and_a_click_there_corrects_from_it_on()
    {
        using var theme = new DarkBorderTheme();
        using var picking = await Picking.OpenAsync();
        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        await picking.AnalysedAsync();

        picking.Seek(1);
        // What the frame shows of the track is tinted before the first click there.
        await picking.UntilAsync(() => picking.Overlay.Scene is { Picked.Count: 1, Dots.Count: 0 });
        Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Not.Null);
        picking.Capture("preview-second-frame");

        // A plain click on it takes away, from a set of this frame that starts with a click inside what it shows.
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 3);
        BackgroundRemovalPick[] picks = [.. picking.Effect.Picks.Value];
        Assert.Multiple(() =>
        {
            Assert.That(picks.Skip(1).Select(pick => (pick.Frame, pick.Subject, pick.Adds)),
                Is.EqualTo(new[] { (30, 0, true), (30, 0, false) }));
            Assert.That(picks[1].X, Is.EqualTo(s_disc.X).Within(0.1));
        });
        picking.Editor.HistoryManager.Undo();
        Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1), "One click, one step.");
        await picking.ClickAsync(s_box.X, s_box.Y, picks: 2);
        Assert.That(picking.Effect.Picks.Value[1], Is.EqualTo(picking.Effect.Picks.Value[1] with { Frame = 30, Subject = 1 }));
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_subject_that_is_not_seen_on_some_frames_is_told_with_a_link_to_the_first()
    {
        using var theme = new DarkBorderTheme();
        using var picking = await Picking.OpenAsync();
        for (int frame = 36; frame < 60; frame++)
            picking.Host.Models.Tracker.Hidden.Add(frame);
        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        picking.Key(Key.Enter, PhysicalKey.Enter);

        BackgroundRemovalRow hidden = await RowAsync(picking.Panel, row => row.Action == BackgroundRemovalAction.GoToHidden);
        await CaptureAsync(picking.Panel, "hidden");
        (double text, double link) = (Middle(picking.Panel, "text"), Middle(picking.Panel, "linkButton"));
        Assert.Multiple(() =>
        {
            // The frame 36 is at 1.2 seconds.
            Assert.That(hidden.Text, Is.EqualTo("0:01から被写体が見えません"));
            Assert.That(hidden.Mark, Is.EqualTo(BackgroundRemovalMark.Warning));
            Assert.That(link, Is.EqualTo(text).Within(0.5), "The words of the link are on the line of the text.");
        });

        Click(picking.Panel, "linkButton");
        Assert.That(picking.Panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.2)));
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_first_use_shows_the_download_of_the_model_that_follows_and_a_failure_can_be_tried_again()
    {
        using var theme = new DarkBorderTheme();
        using var picking = await Picking.OpenAsync();
        picking.Host.Models.TrackerState = MatteModelDownloadState.Downloading;
        picking.PressSwitch(BackgroundRemovalSubjects.Picked);
        BackgroundRemovalRow downloading = await RowAsync(
            picking.Panel, row => row.Action == BackgroundRemovalAction.CancelPickerDownload);
        await CaptureAsync(picking.Panel, "tracker-downloading");
        Assert.Multiple(() =>
        {
            Assert.That(downloading.Text, Is.EqualTo("モデルをダウンロード中"));
            Assert.That(downloading.Detail, Is.EqualTo("38 / 100 MB"));
            Assert.That(downloading.Progress, Is.EqualTo(0.38).Within(0.001));
        });

        Click(picking.Panel, "stopButton");
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
            Assert.That(picking.Host.Models.TrackerState, Is.EqualTo(MatteModelDownloadState.Missing));
        });

        picking.Host.Models.Failure = new RuntimeComponentFailure(RuntimeComponentFailureKind.Offline, "offline") { Host = "github.com" };
        picking.PressButton();
        picking.Host.Models.TrackerState = MatteModelDownloadState.Failed;
        BackgroundRemovalRow failed = await RowAsync(picking.Panel, row => row.Action == BackgroundRemovalAction.PickAgain);
        await CaptureAsync(picking.Panel, "tracker-download-failed");
        Assert.That(failed.Text, Is.EqualTo("モデルをダウンロードできません"));

        picking.Host.Models.AfterRetry = MatteModelDownloadState.Ready;
        Click(picking.Panel, "linkButton");
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
    }

    [AvaloniaTest]
    public async Task The_field_is_only_there_where_a_click_has_an_effect()
    {
        using var theme = new DarkBorderTheme();
        using var host = new BackgroundRemovalTestHost(canPick: true);
        host.Models.Open();
        // On a group the effect has the picture that the group draws, where a click has nothing to pick on.
        DrawableGroup group = WithRemoval(new DrawableGroup { Children = { host.CreatePeopleObject("grouped") } });
        SourceVideo inGroup = WithRemoval(host.CreatePeopleObject("member"));
        group.Children.Add(inGroup);
        BackgroundRemoval RemovalOf(Drawable drawable)
            => ((FilterEffectGroup)drawable.FilterEffect.Value!).Children.OfType<BackgroundRemoval>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(BackgroundRemovalFinder.CanPick(RemovalOf(group)), Is.False);
            Assert.That(BackgroundRemovalFinder.CanPick(RemovalOf(inGroup)), Is.True);
        });

        using Panel_ behind = await OpenRemovalAsync(() =>
        {
            SourceVideo video = host.CreatePeopleObject("behind");
            ((FilterEffectGroup)video.FilterEffect.Value!).Children.Add(new Blur());
            return video;
        });
        // The removal is the second effect there.
        ((FilterEffectEditorViewModel)behind.EffectRows[1].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
        Assert.That(Model(behind).ShowsSubjects.Value, Is.False);
    }

    private static Button PickButton(Panel_ panel)
        => View(panel).GetVisualDescendants().OfType<Button>().Single(button => button.Name == "pickButton");

    // The panel, and the preview beside it in a window of its own.
    private sealed class Picking : IDisposable
    {
        private readonly PlayerView _view;
        private readonly Window _window;
        private int _presses;

        private Picking(BackgroundRemovalTestHost host, Panel_ panel)
        {
            Host = host;
            Panel = panel;
            _view = new PlayerView { DataContext = panel.EditorContext.Player };
            _window = new Window { Content = _view, Width = 700, Height = 600 };
            Beutl.Controls.ControlConfiguration.SetConfiguration(_window, TestShell.Configuration);
            _window.Show();
            HeadlessTestHelpers.Render(4);
        }

        public BackgroundRemovalTestHost Host { get; }

        public Panel_ Panel { get; }

        public EditViewModel Editor => Panel.EditorContext;

        public BackgroundRemoval Effect => Model(Panel).Effect!;

        public SubjectPickOverlay Overlay => _view.FindControl<SubjectPickOverlay>("subjectPickOverlay")!;

        public string? Hint => _view.FindControl<Beutl.Controls.SafeLiveRegionTextBlock>("puppetPlacementMessage")!.Text;

        public static async Task<Picking> OpenAsync(Action<SourceVideo>? arrange = null)
        {
            var host = new BackgroundRemovalTestHost(canPick: true);
            host.Models.Open();
            Panel_ panel = await OpenRemovalAsync(() =>
            {
                SourceVideo video = host.CreatePeopleObject("people");
                arrange?.Invoke(video);
                return video;
            });
            return new Picking(host, panel);
        }

        public AvaPoint AtFrame(double x, double y)
            => Avalonia.VisualExtensions.TranslatePoint(
                _view.image, _view.ViewportTransform!.ToPreview(new AvaPoint(x, y)), _window)!.Value;

        // The video fills the width of the frame and is 60 pixels down.
        private AvaPoint At(float x, float y) => AtFrame(x * 640, 60 + (y * 360));

        public AvaPoint InWindow(AvaPoint inOverlay)
            => Avalonia.VisualExtensions.TranslatePoint(Overlay, inOverlay, _window)!.Value;

        public void ClickAt(AvaPoint at, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            _window.MouseMove(at, modifiers);
            _window.MouseDown(at, MouseButton.Left, modifiers);
            _window.MouseUp(at, MouseButton.Left, modifiers);
            HeadlessTestHelpers.Render();
        }

        public void Click(float x, float y, RawInputModifiers modifiers = RawInputModifiers.None) => ClickAt(At(x, y), modifiers);

        public async Task ClickAsync(float x, float y, int picks, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            Click(x, y, modifiers);
            await UntilAsync(() => Effect.Picks.Value.Count == picks);
            await SettledAsync();
        }

        public void Hover(float x, float y)
        {
            _window.MouseMove(At(x, y));
            HeadlessTestHelpers.Render();
        }

        public void Key(Key key, PhysicalKey physical)
        {
            _window.KeyPress(key, RawInputModifiers.None, physical, null);
            _window.KeyRelease(key, RawInputModifiers.None, physical, null);
            HeadlessTestHelpers.Render();
        }

        public void Seek(double seconds)
        {
            Panel.Clock.Seek(MediaTime.FromSeconds(seconds));
            HeadlessTestHelpers.Render();
        }

        public void PressSwitch(BackgroundRemovalSubjects word)
        {
            BackgroundRemovalSubjectsEditor editor = View(Panel).GetVisualDescendants()
                .OfType<BackgroundRemovalSubjectsEditor>().Single();
            TabStripItem item = editor.GetVisualDescendants().OfType<TabStripItem>().Single(item => word.Equals(item.Tag));
            // Not at the place of the press before, which would make two quick ones a double click.
            double aside = _presses++ % 2 == 0 ? -8 : 8;
            AvaPoint at = Avalonia.VisualExtensions.TranslatePoint(
                item, new AvaPoint((item.Bounds.Width / 2) + aside, item.Bounds.Height / 2), Panel.Window)!.Value;
            Panel.Window.MouseDown(at, MouseButton.Left);
            Panel.Window.MouseUp(at, MouseButton.Left);
            HeadlessTestHelpers.Render(4);
        }

        public void PressButton() => ElementPanelTests.Click(Panel, "pickButton");

        public Task UntilAsync(Func<bool> condition) => HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return condition();
        });

        // The picture is there, and everything that was asked of the model has been answered.
        public Task ShownAsync() => UntilAsync(
            () => Overlay.Scene != null && Editor.Player.SubjectPicking.Value is { Settled.IsCompleted: true });

        public Task SettledAsync() => UntilAsync(() => Editor.Player.SubjectPicking.Value is not { Settled.IsCompleted: false });

        public Task AnalysedAsync() => UntilAsync(() => Session(Panel).IsSettled && Model(Panel).Row.Value is null
            && Session(Panel).GetElementProgress(Panel.Element) == null);

        public void Capture(string name)
        {
            HeadlessTestHelpers.Render(4);
            HeadlessCapture.SaveIfRequested(_view, "BackgroundRemoval", name);
        }

        public void Dispose()
        {
            _window.Close();
            HeadlessTestHelpers.Settle();
            Panel.Dispose();
            Host.Dispose();
        }
    }
}
