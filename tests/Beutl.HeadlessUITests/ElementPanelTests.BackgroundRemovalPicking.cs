using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.BackgroundMattes;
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
using Beutl.Media.Pixel;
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

        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        Assert.Multiple(() =>
        {
            Assert.That(picking.Effect.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.Picked));
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Not.Null);
            Assert.That(PickButton(picking.Panel).IsEffectivelyVisible, Is.True);
            Assert.That(picking.Words, Is.EqualTo(GraphicsStrings.BackgroundRemoval_PickHint));
            Assert.That(picking.Bar.IsEffectivelyVisible, Is.True);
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
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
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
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
        picking.PressButton();
        await picking.ShownAsync();
        picking.PressButton();
        Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);

        // All of them again keeps the clicks for later.
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.All);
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
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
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
    public async Task A_click_that_was_taken_can_be_undone_while_its_mask_is_made()
    {
        using var picking = await Picking.OpenAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        SubjectPickingSession session = picking.Editor.Player.SubjectPicking.Value!;
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);

        // The model has answered the click by itself, and is held back from the mask of the two together.
        using (picking.Effect.Picks.GetObservable().Subscribe(picks =>
        {
            if (picks.Count == 2) picking.Host.Models.TrackerState = MatteModelDownloadState.Downloading;
        }))
        {
            // Without a pointer, as from a finger: where one hovers, the two together were looked at before the click.
            session.Click(0.36f, 0.5f, asksToTakeAway: false);
            await picking.UntilAsync(() => picking.Effect.Picks.Value.Count == 2);
        }

        int dots = session.Scene!.Dots.Count;
        session.UndoClick();
        int left = picking.Effect.Picks.Value.Count;
        picking.Host.Models.TrackerState = MatteModelDownloadState.Ready;
        await picking.SettledAsync();

        Assert.That((dots, left, picking.Effect.Picks.Value.Count), Is.EqualTo((2, 1, 1)));
    }

    // The tint under the pointer is what the click leaves: what the frame shows already, and what is added.
    [AvaloniaTest]
    public async Task What_is_added_on_another_frame_keeps_what_was_followed_there()
    {
        using var picking = await Picking.OpenAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        await picking.AnalysedAsync();
        picking.Seek(1);
        await picking.UntilAsync(() => picking.Overlay.Scene is { Picked.Count: 1, Dots.Count: 0 });
        byte[] followed = [.. picking.Overlay.Scene!.Picked[0].Mask.Values];

        picking.Hover(0.36f, 0.5f);
        await picking.UntilAsync(() => picking.Overlay.Scene?.Hovered != null);
        byte[] hovered = [.. picking.Overlay.Scene!.Hovered!.Values];
        await picking.ClickAsync(0.36f, 0.5f, picks: 3);
        byte[] picked = [.. picking.Overlay.Scene!.Picked.Single().Mask.Values];

        Assert.Multiple(() =>
        {
            Assert.That(followed.Zip(picked).Count(pair => pair.First > 127 && pair.Second <= 127), Is.Zero, "Nothing of it is lost.");
            Assert.That(picked.Count(value => value > 127), Is.GreaterThan(followed.Count(value => value > 127)));
            Assert.That(hovered, Is.EqualTo(picked));
        });
        picking.Editor.HistoryManager.Undo();
        Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1), "One click, one step.");
    }

    [AvaloniaTest]
    public async Task Escape_leaves_a_click_that_the_picking_before_still_waited_for()
    {
        using var picking = await Picking.OpenAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        picking.Host.Models.TrackerState = MatteModelDownloadState.Downloading;
        picking.Click(s_disc.X, s_disc.Y);
        picking.Key(Key.Enter, PhysicalKey.Enter);
        picking.PressButton();
        Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Not.Null);
        picking.Host.Models.TrackerState = MatteModelDownloadState.Ready;
        await picking.UntilAsync(() => picking.Effect.Picks.Value.Count == 1);
        await picking.ShownAsync();
        await picking.ClickAsync(s_box.X, s_box.Y, picks: 2);

        picking.Key(Key.Escape, PhysicalKey.Escape);

        Assert.That(picking.Effect.Picks.Value.Select(pick => pick.X), Is.EqualTo(new[] { s_disc.X }).Within(0.01));
        Assert.That(picking.Effect.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.Picked));
    }

    // By the shortcut and the menu, which the bar has no part in.
    [AvaloniaTest]
    public async Task Undo_takes_back_the_click_that_still_waits_and_not_the_one_before_it()
    {
        using var picking = await Picking.OpenAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        BackgroundRemovalPicks first = picking.Effect.Picks.Value;
        picking.Host.Models.TrackerState = MatteModelDownloadState.Downloading;
        picking.Click(s_box.X, s_box.Y);

        await picking.Editor.UndoAsync();
        BackgroundRemovalPicks left = picking.Effect.Picks.Value;
        picking.Host.Models.TrackerState = MatteModelDownloadState.Ready;
        await picking.SettledAsync();
        BackgroundRemovalPicks settled = picking.Effect.Picks.Value;
        await picking.Editor.UndoAsync();

        Assert.That((left, settled), Is.EqualTo((first, first)));
        Assert.That(picking.Effect.Picks.Value, Is.Empty);
    }

    [AvaloniaTest]
    public async Task Resetting_the_effect_keeps_every_subject_again_in_one_step()
    {
        using var picking = await Picking.OpenAsync();
        picking.Effect.Picks.Value = new BackgroundRemovalPicks([new BackgroundRemovalPick(0, 0.25f, 0.5f, true, 0)]);
        picking.Effect.Subjects.Value = BackgroundRemovalSubjects.Picked;
        picking.Effect.Feather.Value = 5;
        picking.Editor.HistoryManager.Commit(CommandNames.PickSubject);
        HeadlessTestHelpers.Render();

        View(picking.Panel).GetVisualAncestors().OfType<Control>()
            .Select(control => control.DataContext).OfType<IObjectRowViewModel>().First().ResetProperties();
        (BackgroundRemovalSubjects, float) reset = (picking.Effect.Subjects.Value, picking.Effect.Feather.Value);
        picking.Editor.HistoryManager.Undo();

        Assert.That(reset, Is.EqualTo((BackgroundRemovalSubjects.All, 1f)));
        Assert.That(
            (picking.Effect.Subjects.Value, picking.Effect.Feather.Value), Is.EqualTo((BackgroundRemovalSubjects.Picked, 5f)));
    }

    [AvaloniaTest]
    public async Task A_click_that_still_waits_is_let_go_of_when_the_editor_closes()
    {
        using var picking = await Picking.OpenAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        SubjectPickingSession session = picking.Editor.Player.SubjectPicking.Value!;
        BackgroundRemoval effect = picking.Effect;
        picking.Host.Models.TrackerState = MatteModelDownloadState.Downloading;
        picking.Click(s_disc.X, s_disc.Y);
        picking.Key(Key.Enter, PhysicalKey.Enter);
        bool waits = !session.IsDisposed;

        await TestReset.ResetShellAsync();

        Assert.That((waits, session.IsDisposed, effect.Picks.Value.Count), Is.EqualTo((true, true, 0)));
    }

    // As each time that the analysis has added mattes, after which the preview is drawn anew.
    [AvaloniaTest]
    public async Task The_picture_stays_and_takes_clicks_while_the_renderer_has_yet_to_draw_it_again()
    {
        using var picking = await Picking.OpenAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        SubjectPickingSession session = picking.Editor.Player.SubjectPicking.Value!;

        picking.Editor.Renderer.Value.ClearAllCaches();
        bool isForgotten = await picking.Editor.Player.FindSubjectPlacementAsync(picking.Effect) == null;
        session.Refresh();
        await session.Settled;

        Assert.That((isForgotten, session.Scene != null), Is.EqualTo((true, true)));
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
    }

    [AvaloniaTest]
    public async Task A_click_that_the_model_has_yet_to_answer_is_kept_by_Enter_and_dropped_by_Escape()
    {
        using var picking = await Picking.OpenAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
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
            // What is kept is only known once the click is answered.
            Assert.That(picking.Effect.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.Picked));
        });
        picking.Host.Models.TrackerState = MatteModelDownloadState.Ready;
        await picking.UntilAsync(() => session.Settled.IsCompleted);
        Assert.Multiple(() =>
        {
            Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));
            Assert.That(picking.Effect.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.Picked));
        });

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

    // In no language of its own: the first test that shows a field for a file gives the words of its theme to all that follow.
    [AvaloniaTest]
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
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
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
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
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
                Is.EqualTo(new[] { (BackgroundRemovalTestHost.PickRate, 0, true), (BackgroundRemovalTestHost.PickRate, 0, false) }));
            Assert.That(picks[1].X, Is.EqualTo(s_disc.X).Within(0.1));
        });
        picking.Editor.HistoryManager.Undo();
        Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1), "One click, one step.");
        await picking.ClickAsync(s_box.X, s_box.Y, picks: 2);
        Assert.That(picking.Effect.Picks.Value[1], Is.EqualTo(picking.Effect.Picks.Value[1] with { Frame = BackgroundRemovalTestHost.PickRate, Subject = 1 }));
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_subject_that_is_not_seen_on_some_frames_is_told_with_a_link_to_the_first()
    {
        using var theme = new DarkBorderTheme();
        using var picking = await Picking.OpenAsync();
        for (int frame = 12; frame < 20; frame++)
            picking.Host.Models.Tracker.Hidden.Add(frame);
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        picking.Key(Key.Enter, PhysicalKey.Enter);

        BackgroundRemovalRow hidden = await RowAsync(picking.Panel, row => row.Action == BackgroundRemovalAction.GoToHidden);
        await CaptureAsync(picking.Panel, "hidden");
        (double text, double link) = (Middle(picking.Panel, "text"), Middle(picking.Panel, "linkButton"));
        Assert.Multiple(() =>
        {
            // The frame 12 is at 1.2 seconds, and a scene of 30 frames a second shows it from the frame before on, which is nearer to it
            // than to the frame 11.
            Assert.That(hidden.Text, Is.EqualTo("0:01から被写体が見えません"));
            Assert.That(hidden.Mark, Is.EqualTo(BackgroundRemovalMark.Warning));
            Assert.That(link, Is.EqualTo(text).Within(0.5), "The words of the link are on the line of the text.");
        });

        Click(picking.Panel, "linkButton");
        Assert.That(picking.Panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromFrames(35, new Rational(30, 1))));
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_first_use_shows_the_download_of_the_model_that_follows_and_a_failure_can_be_tried_again()
    {
        using var theme = new DarkBorderTheme();
        using var picking = await Picking.OpenAsync();
        picking.Host.Models.TrackerState = MatteModelDownloadState.Downloading;
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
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
            Assert.That(picking.Effect.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.All));
        });

        picking.Host.Models.Failure = new RuntimeComponentFailure(RuntimeComponentFailureKind.Offline, "offline") { Host = "github.com" };
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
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

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_bar_takes_back_the_clicks_of_this_picking_and_nothing_before_it()
    {
        using var theme = new DarkBorderTheme();
        using var picking = await Picking.OpenAsync();
        // A subject that was picked before.
        picking.Effect.Subjects.Value = BackgroundRemovalSubjects.Picked;
        picking.Effect.Picks.Value = new BackgroundRemovalPicks([new BackgroundRemovalPick(0, s_box.X, s_box.Y, true, 0)]);
        picking.Editor.HistoryManager.Commit(CommandNames.PickSubject);
        HeadlessTestHelpers.Render(4);
        picking.PressButton();
        await picking.ShownAsync();
        Assert.Multiple(() =>
        {
            Assert.That(picking.Undo.IsEffectivelyEnabled, Is.False, "This picking has added nothing.");
            Assert.That(picking.Done.IsEffectivelyEnabled, Is.True);
            Assert.That(Avalonia.Automation.AutomationProperties.GetName(picking.Undo), Is.EqualTo(Strings.Undo));
            Assert.That(ToolTip.GetTip(picking.Undo), Is.EqualTo(Strings.Undo));
        });
        picking.Press(picking.Undo);
        Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));

        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 2);
        await picking.UntilAsync(() => picking.Undo.IsEffectivelyEnabled);
        // Something else that is edited in between stays.
        picking.Effect.Feather.Value = 3;
        picking.Editor.HistoryManager.Commit(CommandNames.ChangeSceneSettings);
        picking.Press(picking.Undo);
        await picking.UntilAsync(() => picking.Effect.Picks.Value.Count == 1 && !picking.Undo.IsEffectivelyEnabled);
        Assert.That(picking.Effect.Feather.Value, Is.EqualTo(3));

        // Where the click is the last step, it is undone as with the key.
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 2);
        int steps = picking.Editor.HistoryManager.UndoCount;
        picking.Press(picking.Undo);
        Assert.That(picking.Editor.HistoryManager.UndoCount, Is.EqualTo(steps - 1));
        await picking.UntilAsync(() => !picking.Undo.IsEffectivelyEnabled);
        // With the key as well the button has nothing left.
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 2);
        picking.Editor.HistoryManager.Undo();
        await picking.UntilAsync(() => !picking.Undo.IsEffectivelyEnabled);

        // The keys of the preview still work after a click on the button.
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 2);
        await picking.UntilAsync(() => picking.Undo.IsEffectivelyEnabled);
        picking.Press(picking.Undo);
        picking.Key(Key.Escape, PhysicalKey.Escape);
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
            Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Cancel_of_the_bar_is_Escape_and_Done_is_Enter()
    {
        using var picking = await Picking.OpenAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        Assert.Multiple(() =>
        {
            Assert.That(picking.Done.IsEffectivelyEnabled, Is.False, "Nothing is picked.");
            Assert.That(ToolTip.GetTip(picking.Cancel), Is.EqualTo($"{Strings.Cancel} (Esc)"));
            Assert.That(ToolTip.GetTip(picking.Done), Is.EqualTo($"{Strings.Done} (Enter)"));
        });
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        await picking.UntilAsync(() => picking.Done.IsEffectivelyEnabled);
        picking.Press(picking.Done);
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
            Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));
        });

        picking.PressButton();
        await picking.ShownAsync();
        await picking.ClickAsync(s_box.X, s_box.Y, picks: 2);
        picking.Press(picking.Cancel);
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
            Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Nothing_under_the_bar_is_picked_or_hovered()
    {
        // Filling the frame, the video reaches under the bar.
        using var picking = await Picking.OpenAsync(video => video.FrameFit.Value = FrameFit.Fill);
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        AvaPoint words = picking.MiddleOf(picking.Message);
        AvaPoint above = words.WithY(words.Y - picking.Bar.Bounds.Height - 8);
        picking.Point(above);
        await picking.UntilAsync(() => picking.Overlay.Scene?.Hovered != null);
        picking.Point(words);
        await picking.UntilAsync(() => picking.Overlay.Scene?.Hovered == null);
        await picking.SettledAsync();
        Assert.That(picking.Overlay.Scene!.Hovered, Is.Null);

        picking.ClickAt(words);
        await picking.SettledAsync();
        Assert.That(picking.Effect.Picks.Value, Is.Empty);
        // Just above it the video is.
        picking.ClickAt(above);
        await picking.UntilAsync(() => picking.Effect.Picks.Value.Count == 1);
    }

    [AvaloniaTest]
    public async Task With_nothing_picked_the_end_of_picking_keeps_every_subject_again()
    {
        using var picking = await Picking.OpenAsync();
        PlayerViewModel player = picking.Editor.Player;
        HistoryManager history = picking.Editor.HistoryManager;
        BackgroundRemovalSubjects Subjects() => picking.Effect.Subjects.Value;

        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        picking.Key(Key.Enter, PhysicalKey.Enter);
        Assert.That(Subjects(), Is.EqualTo(BackgroundRemovalSubjects.All));
        history.Undo();
        Assert.That(Subjects(), Is.EqualTo(BackgroundRemovalSubjects.Picked), "It is a step of its own.");
        history.Undo();

        // Taking the clicks back and the switch are one step.
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        picking.Key(Key.Escape, PhysicalKey.Escape);
        Assert.Multiple(() =>
        {
            Assert.That(picking.Effect.Picks.Value, Is.Empty);
            Assert.That(Subjects(), Is.EqualTo(BackgroundRemovalSubjects.All));
        });
        history.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(1));
            Assert.That(Subjects(), Is.EqualTo(BackgroundRemovalSubjects.Picked));
        });
        history.Undo();
        history.Undo();
        Assert.That(Subjects(), Is.EqualTo(BackgroundRemovalSubjects.All));

        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        player.SelectPreviewTool(PreviewTool.Crop);
        Assert.That(Subjects(), Is.EqualTo(BackgroundRemovalSubjects.All));
        player.SelectPreviewTool(PreviewTool.Move);

        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        ((IEditorSelection)picking.Editor.GetService(typeof(IEditorSelection))!).SelectOnly([]);
        await picking.UntilAsync(() => Subjects() == BackgroundRemovalSubjects.All);
        Assert.That(player.SubjectPicking.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task Hovering_keeps_the_last_of_what_it_was_shown_alone()
    {
        using var picking = await Picking.OpenAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        SubjectPickingSession session = picking.Editor.Player.SubjectPicking.Value!;

        async Task HoverAsync(float x, float y)
        {
            BackgroundMatte? before = picking.Overlay.Scene!.Hovered;
            picking.Hover(x, y);
            await picking.UntilAsync(() => picking.Overlay.Scene!.Hovered is { } shown && !ReferenceEquals(shown, before));
            await picking.SettledAsync();
        }

        // Away from the disc, and then beside it, where what a click picks is answered with the disc.
        for (int step = 0; step < 6; step++)
            await HoverAsync(0.55f + (step * 0.03f), 0.2f);
        for (int step = 0; step < 6; step++)
            await HoverAsync(0.36f + (step * 0.004f), 0.5f);

        // The click of the project, and the last of the pointer by itself and with the disc.
        Assert.That(session.KeptMasks, Is.EqualTo(3));
    }

    [AvaloniaTest]
    public async Task A_click_is_taken_on_the_frame_it_was_made_on_after_the_playhead_has_moved()
    {
        using var picking = await Picking.OpenAsync();
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        SubjectPickingSession session = picking.Editor.Player.SubjectPicking.Value!;
        object first = picking.Overlay.Scene!.Picture;
        // The tracker is on its way, so the click waits for it.
        picking.Host.Models.TrackerState = MatteModelDownloadState.Downloading;
        picking.Click(s_disc.X, s_disc.Y);
        picking.Seek(1);
        await picking.UntilAsync(() => picking.Overlay.Scene is { } shown && !ReferenceEquals(shown.Picture, first));
        Assert.That(picking.Effect.Picks.Value, Is.Empty);

        picking.Host.Models.TrackerState = MatteModelDownloadState.Ready;
        await picking.UntilAsync(() => session.Settled.IsCompleted && picking.Effect.Picks.Value.Count == 1);
        Assert.That(picking.Effect.Picks.Value[0].Frame, Is.Zero);
    }

    // The group draws its video moved, turned and made smaller, which the preview has to see through. Where the disc is drawn is
    // taken from the rendered frame.
    [AvaloniaTest]
    public async Task A_click_is_read_on_a_video_in_a_group_that_is_moved_turned_and_scaled()
    {
        await TestReset.ResetShellAsync();
        using var host = new BackgroundRemovalTestHost(canPick: true);
        host.Models.Open();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("picking-group", 640, 480);
        SourceVideo video = WithRemoval(host.CreatePeopleObject("grouped"));
        var group = new DrawableGroup { Children = { video } };
        group.Transform.Value = new MatrixTransform(
            Matrix.CreateScale(0.7f, 0.7f) * Matrix.CreateRotation(0.4f) * Matrix.CreateTranslation(60, -30));
        await TestShell.AddElementAsync(editor, () => group, MediaTime.Zero, MediaTime.FromSeconds(2));
        ((IEditorSelection)editor.GetService(typeof(IEditorSelection))!).Select(scene.Children.Single());
        var effect = ((FilterEffectGroup)video.FilterEffect.Value!).Children.OfType<BackgroundRemoval>().Single();
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 700, Height = 600 };
        Beutl.Controls.ControlConfiguration.SetConfiguration(window, TestShell.Configuration);
        try
        {
            window.Show();
            var session = (BackgroundRemovalSession)editor.GetService(typeof(BackgroundRemovalSession))!;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return session.IsSettled && session.GetActivities().Count == 0;
            });
            (double x, double y) = await FindDiscAsync(editor);

            editor.Player.StartPickingSubjects(effect);
            var overlay = view.FindControl<SubjectPickOverlay>("subjectPickOverlay")!;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return overlay.Scene != null && editor.Player.SubjectPicking.Value is { Settled.IsCompleted: true };
            });
            AvaPoint at = Avalonia.VisualExtensions.TranslatePoint(
                view.image, view.ViewportTransform!.ToPreview(new AvaPoint(x, y)), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return effect.Picks.Value.Count == 1;
            });

            Assert.Multiple(() =>
            {
                Assert.That(effect.Picks.Value[0].X, Is.EqualTo(s_disc.X).Within(0.01));
                Assert.That(effect.Picks.Value[0].Y, Is.EqualTo(s_disc.Y).Within(0.01));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The middle of the orange that the frame shows, in its pixels.
    private static async Task<(double X, double Y)> FindDiscAsync(EditViewModel editor)
    {
        using Bitmap frame = await editor.Player.DrawFrameAtFullScale();
        using Bitmap pixels = frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
        double x = 0, y = 0;
        int count = 0;
        for (int row = 0; row < pixels.Height; row++)
        {
            Span<Bgra8888> line = pixels.GetRow<Bgra8888>(row);
            for (int column = 0; column < line.Length; column++)
            {
                Bgra8888 pixel = line[column];
                if (pixel.R > 120 && pixel.R > pixel.B * 2 && pixel.G > pixel.B)
                {
                    x += column + 0.5;
                    y += row + 0.5;
                    count++;
                }
            }
        }

        Assert.That(count, Is.GreaterThan(100), "The disc is drawn.");
        return (x / count, y / count);
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public Task The_bar_fits_a_narrow_preview_in_Japanese() => BarFitsAsync("bar-narrow-ja");

    [AvaloniaTest, SetCulture("de-DE"), SetUICulture("de-DE")]
    public Task The_bar_fits_a_narrow_preview_in_German() => BarFitsAsync("bar-narrow-de");

    private static async Task BarFitsAsync(string capture)
    {
        using var theme = new DarkBorderTheme();
        using var picking = await Picking.OpenAsync(width: 320);
        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        await picking.ClickAsync(s_disc.X, s_disc.Y, picks: 1);
        // Until the bar has come in, and its button has its enabled look.
        await picking.UntilAsync(() => picking.Done.IsEffectivelyEnabled);
        HeadlessTestHelpers.Render(30);
        picking.Capture(capture);

        Avalonia.Rect Within(Control control) => new(
            Avalonia.VisualExtensions.TranslatePoint(control, default, picking.Viewport)!.Value, control.Bounds.Size);
        Avalonia.Rect bar = Within(picking.Bar);
        Assert.Multiple(() =>
        {
            Assert.That(bar.Left, Is.GreaterThanOrEqualTo(0));
            Assert.That(bar.Right, Is.LessThanOrEqualTo(picking.Viewport.Bounds.Width));
            Assert.That(picking.Message.TextLayout.Width, Is.LessThanOrEqualTo(picking.Message.Bounds.Width + 0.5), "No word is cut.");
            foreach (Control control in new Control[] { picking.Message, picking.Undo, picking.Cancel, picking.Done })
            {
                Assert.That(bar.Inflate(0.5).Contains(Within(control)), Is.True, control.Name);
                Assert.That(control.Bounds.Width, Is.GreaterThanOrEqualTo(control.DesiredSize.Width - control.Margin.Left
                    - control.Margin.Right - 0.5), control.Name);
            }
        });
    }

    [AvaloniaTest]
    public async Task A_switched_off_effect_keeps_the_field_and_picks_nothing()
    {
        using var picking = await Picking.OpenAsync();
        PlayerViewModel player = picking.Editor.Player;
        var drawable = (Drawable)picking.Panel.Element.Objects[0];
        var group = (FilterEffectGroup)drawable.FilterEffect.Value!;

        async Task SwitchAsync(FilterEffect effect, bool isOn)
        {
            effect.IsEnabled.Value = isOn;
            picking.Editor.HistoryManager.Commit(CommandNames.ChangeSceneSettings);
            await picking.UntilAsync(() => Model(picking.Panel).CanStartPicking.Value
                == (effect.IsEnabled.Value && picking.Effect.IsEnabled.Value && group.IsEnabled.Value));
        }

        // The effect itself, and the group of effects around it.
        foreach (FilterEffect off in new FilterEffect[] { picking.Effect, group })
        {
            await SwitchAsync(off, false);
            await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
            Assert.Multiple(() =>
            {
                Assert.That(Model(picking.Panel).ShowsSubjects.Value, Is.True);
                Assert.That(picking.Effect.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.Picked));
                Assert.That(player.SubjectPicking.Value, Is.Null);
                Assert.That(PickButton(picking.Panel).IsEffectivelyEnabled, Is.False);
            });

            await SwitchAsync(off, true);
            picking.PressButton();
            await picking.ShownAsync();
            int picked = picking.Effect.Picks.Value.Count;
            await picking.ClickAsync(off == group ? s_box.X : s_disc.X, s_disc.Y, picks: picked + 1);

            await SwitchAsync(off, false);
            await picking.UntilAsync(() => player.SubjectPicking.Value == null);
            Assert.Multiple(() =>
            {
                Assert.That(picking.Effect.Picks.Value, Has.Count.EqualTo(picked + 1));
                Assert.That(picking.Effect.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.Picked));
            });
            await SwitchAsync(off, true);
            await picking.PressSwitchAsync(BackgroundRemovalSubjects.All);
        }
    }

    private static Button PickButton(Panel_ panel)
        => View(panel).GetVisualDescendants().OfType<Button>().Single(button => button.Name == "pickButton");

    // The panel, and the preview beside it in a window of its own.
    private sealed class Picking : IDisposable
    {
        private readonly PlayerView _view;
        private readonly Window _window;
        private int _presses;

        private Picking(BackgroundRemovalTestHost host, Panel_ panel, double width)
        {
            Host = host;
            Panel = panel;
            _view = new PlayerView { DataContext = panel.EditorContext.Player };
            _window = new Window { Content = _view, Width = width, Height = 600 };
            Beutl.Controls.ControlConfiguration.SetConfiguration(_window, TestShell.Configuration);
            _window.Show();
            HeadlessTestHelpers.Render(4);
        }

        public BackgroundRemovalTestHost Host { get; }

        public Panel_ Panel { get; }

        public EditViewModel Editor => Panel.EditorContext;

        public BackgroundRemoval Effect => Model(Panel).Effect!;

        public T Find<T>(string name) where T : Control => _view.FindControl<T>(name)!;

        // Paints from one point of the video to another, as shares of it.
        public void Drag((float X, float Y) from, (float X, float Y) to, RawInputModifiers modifiers = RawInputModifiers.None, bool lifts = true)
        {
            _window.MouseMove(At(from.X, from.Y), modifiers);
            _window.MouseDown(At(from.X, from.Y), MouseButton.Left, modifiers);
            for (int i = 1; i <= 8; i++)
                _window.MouseMove(At(from.X + ((to.X - from.X) * i / 8), from.Y + ((to.Y - from.Y) * i / 8)), modifiers | RawInputModifiers.LeftMouseButton);
            if (lifts) Lift(to);
            HeadlessTestHelpers.Render();
        }

        public void Lift((float X, float Y) at) => _window.MouseUp(At(at.X, at.Y), MouseButton.Left);

        public SubjectPickOverlay Overlay => _view.FindControl<SubjectPickOverlay>("subjectPickOverlay")!;

        public Border Bar => _view.FindControl<Border>("subjectPickBar")!;

        public Beutl.Controls.SafeLiveRegionTextBlock Message
            => _view.FindControl<Beutl.Controls.SafeLiveRegionTextBlock>("subjectPickMessage")!;

        public string? Words => Message.Text;

        public Button Undo => _view.FindControl<Button>("subjectPickUndoButton")!;

        public Button Cancel => _view.FindControl<Button>("subjectPickCancelButton")!;

        public Button Done => _view.FindControl<Button>("subjectPickDoneButton")!;

        public Grid Viewport => _view.FindControl<Grid>("previewViewport")!;

        // Where a control of the preview has its middle in the window.
        public AvaPoint MiddleOf(Control control) => Avalonia.VisualExtensions.TranslatePoint(
            control, new AvaPoint(control.Bounds.Width / 2, control.Bounds.Height / 2), _window)!.Value;

        // A press and a release of the mouse, as the user's, so that the focus goes where theirs would.
        public void Press(Control control) => HeadlessTestHelpers.Click(control, move: true);

        public void Point(AvaPoint at)
        {
            _window.MouseMove(at);
            HeadlessTestHelpers.Render();
        }

        public static async Task<Picking> OpenAsync(Action<SourceVideo>? arrange = null, double width = 700)
        {
            var host = new BackgroundRemovalTestHost(canPick: true);
            host.Models.Open();
            Panel_ panel = await OpenRemovalAsync(() =>
            {
                SourceVideo video = host.CreatePeopleObject("people");
                arrange?.Invoke(video);
                return video;
            });
            return new Picking(host, panel, width);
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

        public async Task PressSwitchAsync(BackgroundRemovalSubjects word)
        {
            BackgroundRemovalSubjectsEditor editor = View(Panel).GetVisualDescendants()
                .OfType<BackgroundRemovalSubjectsEditor>().Single();
            TabStripItem item = editor.GetVisualDescendants().OfType<TabStripItem>().Single(item => word.Equals(item.Tag));
            // The row about an analysis comes and goes above the switch, and moves it. The panel hears of the end of an analysis a moment
            // after it, and lays itself out after that, so the press waits until the row is gone and the switch has stood still.
            AvaPoint? place = null;
            int still = 0;
            await UntilAsync(() =>
            {
                AvaPoint? now = Avalonia.VisualExtensions.TranslatePoint(item, default, Panel.Window);
                bool isQuiet = Session(Panel).IsSettled && Model(Panel).Row.Value?.Action != BackgroundRemovalAction.Stop
                    && Session(Panel).GetActivities().All(activity
                        => activity.Status.State is not (BackgroundMatteAnalysisState.Running or BackgroundMatteAnalysisState.Waiting));
                still = isQuiet && now == place ? still + 1 : 0;
                place = now;
                return still >= 2;
            });
            // Not at the place of the press before, which would make two quick ones a double click.
            double aside = _presses++ % 2 == 0 ? -8 : 8;
            HeadlessTestHelpers.Click(item, new AvaPoint((item.Bounds.Width / 2) + aside, item.Bounds.Height / 2), move: true);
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
