using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.FFmpegIpc;
using Beutl.Language;
using Beutl.Media;
using Beutl.RemoteControl;
using Beutl.Services.OtherComputers;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.HeadlessUITests.ProjectSync;

// The preview of a project on another computer, in the window of this one. The stream comes over a real connection, and a picture is as wide as
// its number.
[TestFixture, NonParallelizable]
public sealed class OtherProjectPreviewTests
{
    private const string StudioName = "Studio PC";
    private SyncedWindow _window = null!;

    private OperatedProject Operated => _window.Studio.Operated;

    private PlayedProject There => Operated.Playback;

    private static OtherProjectViewModel Shown => TestShell.MainViewModel.OtherProject.Value!;

    private static OtherProjectPlayback Playback => Shown.Playback;

    private OtherProjectPreview View => _window.Window.GetVisualDescendants().OfType<OtherProjectPreview>().Single();

    private Player Player => View.FindControl<Player>("Player")!;

    [SetUp]
    public async Task SetUp()
    {
        _window = await SyncedWindow.OpenAsync(StudioName);
        var project = new RemoteProject(
            "id-trip", "Summer trip", "C:\\Videos\\Summer trip.bep", false, 0, 0, RemoteAgentState.Idle, false, DateTime.Today.AddHours(-1), new RemoteSceneSummary(1920, 1080, "30", 12));
        _window.Studio.Listed.Add((project, []));
        Operated.Set(project, () => project, CreateTimeline(12));
        Operated.Providers = new RemoteAgentProviders(
            [new RemoteAgentProvider("claude-code", "Claude Code", true, [new RemoteAgentModel("opus", "Claude Opus", [], IsDefault: true)], "ClaudeCode", "2.1.358")], "claude-code");
        There.ChangeDuration(12);
        _window.Studio.Tell();
        await SyncedWindow.UntilAsync(() => SyncedWindow.List.Rows.OfType<RecentProjectItem>().Any(), "The project is not listed.");
    }

    [TearDown]
    public async Task TearDown() => await _window.DisposeAsync();

    private static RemoteTimelineOverview CreateTimeline(double length) => new("id-trip", "Main.scene", length, "30", [
        new RemoteTimelineTrack(0, "", [new RemoteTimelineElement(Guid.NewGuid().ToString("D"), "Clip", 0, length, RemoteTimelineElementKind.Video, "#77D383", IsEnabled: true)]),
    ], 1, IsTruncated: false);

    private async Task OpenAsync(bool connects = true)
    {
        SyncedWindow.List.Open(SyncedWindow.GetItem("Summer trip", isElsewhere: true));
        await UntilAsync(() => TestShell.MainViewModel.OtherProject.Value is { State.Value: OtherProjectState.Open, Agents.Value: not null }, "The project does not open");
        // The panes still slide to their places, and a click would go to where a button was a frame ago.
        FrameClock.SkipMotion(_window.Window);
        if (!connects) return;

        await UntilShownAsync(1);
        HeadlessTestHelpers.Render(3);
        TakeAsked();
    }

    private async Task UntilAsync(Func<bool> condition, string message)
    {
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(condition, TestLimits.Hang);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"{message}. Asked: {string.Join(", ", There.Asked)}. Notice: {TestShell.MainViewModel.OtherProject.Value?.Notice.Value?.Text}.");
        }
    }

    // The first ones can be too early for the connection.
    private Task UntilShownAsync(byte number) => UntilAsync(() =>
    {
        There.SendPicture(number);
        return Playback.Frame.Value?.Value.Width == number;
    }, $"Picture {number} does not show");

    private string[] TakeAsked()
    {
        var asked = new List<string>();
        while (There.Asked.TryDequeue(out string? one)) asked.Add(one);
        return [.. asked];
    }

    // Waits for it, and takes what was asked up to then.
    private async Task UntilAskedAsync(params string[] asked)
    {
        await UntilAsync(() => There.Asked.Count >= asked.Length, $"Nobody asks for {string.Join(", ", asked)}");
        Assert.That(TakeAsked(), Is.EqualTo(asked));
    }

    private void Press(string part) => HeadlessTestHelpers.Click(Player.GetVisualDescendants().OfType<Button>().Single(button => button.Name == part));

    private void PressKey(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        _window.Window.KeyPressQwerty(key, modifiers);
        _window.Window.KeyReleaseQwerty(key, modifiers);
        HeadlessTestHelpers.Render();
    }

    private static string? ReadNotice() => Shown.Notice.Value?.Text;

    // The panes take some passes of the layout to get their sizes.
    private Task UntilFittedAsync()
    {
        double last = 0;
        return UntilAsync(() =>
        {
            HeadlessTestHelpers.Render(2);
            double width = Shown.Timeline.ViewportWidth.Value, before = last;
            last = width;
            double end = MediaTime.FromSeconds(Operated.Timeline.Duration).TimeToPixel(Shown.Timeline.Options.Value.Scale);
            return width == before && end > width / 2 && end < width;
        }, "The timeline does not show the whole scene");
    }

    [AvaloniaTest]
    public async Task The_frames_and_the_playhead_show_what_plays()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        There.Ready = ready.Task;
        await OpenAsync(connects: false);
        Assert.That(View.FindControl<Image>("Thumbnail")!.IsVisible, Is.True);
        ready.SetResult();
        await UntilShownAsync(4);
        Assert.That(View.FindControl<Image>("Thumbnail")!.IsVisible, Is.False);
        TakeAsked();

        Press("PART_NextButton");
        await UntilAskedAsync("seek 0.033");
        Press("PART_EndButton");
        await UntilAskedAsync("seek 11.967");
        Assert.That(Player.Value, Is.EqualTo(Player.Maximum));
        Press("PART_PreviousButton");
        await UntilAskedAsync("seek 11.933");
        Press("PART_StartButton");
        await UntilAskedAsync("seek 0");

        Press("PART_PlayButton");
        await UntilAskedAsync("play");
        await UntilAsync(() => Playback.CurrentTime.Value > MediaTime.FromSeconds(0.2), "The playhead does not go on");
        MediaTime shown = Shown.Timeline.CurrentTime.Value;
        Assert.That(Player.IsPlaying, Is.True);
        Assert.That(shown, Is.EqualTo(Playback.CurrentTime.Value));
        Assert.That(Player.Value, Is.EqualTo(shown.ToSeconds()).Within(1e-6));
        Press("PART_PlayButton");
        await UntilAsync(() => There.Asked.Count == 2, "It plays on");
        Assert.That(TakeAsked(), Is.EqualTo(new[] { "pause", $"seek {Playback.CurrentTime.Value.ToSeconds():0.###}" }));
        Assert.That(Player.IsPlaying, Is.False);
    }

    [AvaloniaTest]
    public async Task The_seek_bar_the_timeline_and_a_written_time_move_the_playhead()
    {
        await OpenAsync();
        Player.Value = 3;
        await UntilAskedAsync("seek 3");

        var timeline = _window.Window.GetVisualDescendants().OfType<TimelineTabView>().Single();
        Border ruler = timeline.FindControl<Border>("RulerBar")!;
        await UntilFittedAsync();
        Point At(double seconds)
            => ruler.TranslatePoint(new Point(MediaTime.FromSeconds(seconds).TimeToPixel(Shown.Timeline.Options.Value.Scale), 10), _window.Window)!.Value;
        _window.Window.MouseDown(At(6), MouseButton.Left);
        await UntilAskedAsync("seek 6");
        _window.Window.MouseMove(At(8), RawInputModifiers.LeftMouseButton);
        await UntilAskedAsync("seek 8");
        // The way can go on beside the ruler, and end there.
        _window.Window.MouseMove(At(7) + new Point(0, 60), RawInputModifiers.LeftMouseButton);
        await UntilAskedAsync("seek 7");
        _window.Window.MouseUp(At(7) + new Point(0, 60), MouseButton.Left);
        _window.Window.MouseMove(At(2));
        HeadlessTestHelpers.Settle();
        Assert.That(Playback.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
        // An element takes no press for itself, and the rest of the timeline does the same as the ruler.
        ElementView element = timeline.GetVisualDescendants().OfType<ElementView>().Single();
        var row = new Point(0, element.TranslatePoint(new Point(0, element.Bounds.Height / 2), _window.Window)!.Value.Y - At(0).Y);
        _window.Window.MouseDown(At(2) + row, MouseButton.Left);
        await UntilAskedAsync("seek 2");
        _window.Window.MouseMove(At(4) + row + new Point(0, element.Bounds.Height * 2), RawInputModifiers.LeftMouseButton);
        await UntilAskedAsync("seek 4");
        _window.Window.MouseUp(At(4) + row, MouseButton.Left);
        _window.Window.MouseMove(At(5) + row);
        Assert.That(Shown.Timeline.Scene.Children.Single().Start.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(Shown.Timeline.SelectedElements, Is.Empty);
        // The line of its overview only scrolls.
        var overview = timeline.FindControl<TimelineOverview>("Overview")!;
        HeadlessTestHelpers.Click(_window.Window, overview.TranslatePoint(new Point(overview.Bounds.Width / 2, overview.Bounds.Height - 5), _window.Window)!.Value);
        HeadlessTestHelpers.Settle();
        Assert.That(TakeAsked(), Is.Empty);
        Assert.That(Playback.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(4)));

        Assert.That(Playback.TryParseTimecode("150f", out MediaTime target, out _), Is.True);
        Assert.That(target, Is.EqualTo(MediaTime.FromSeconds(5)));
        Assert.That(Playback.TryParseTimecode("390f", out _, out GotoTimecodeError error), Is.False);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.OutOfRange));
    }

    [AvaloniaTest]
    public async Task The_keys_of_the_editor_work_but_not_while_the_user_writes()
    {
        await OpenAsync();
        View.FindControl<Panel>("Viewport")!.Focus();
        PressKey(PhysicalKey.ArrowRight);
        await UntilAskedAsync("seek 0.033");
        PressKey(PhysicalKey.Space);
        await UntilAskedAsync("play");
        PressKey(PhysicalKey.Space);
        await UntilAsync(() => There.Asked.Count == 2, "It plays on");
        PressKey(PhysicalKey.P, RawInputModifiers.Alt);
        Assert.That(Playback.IsFrameOnly.Value, Is.True);
        PressKey(PhysicalKey.Escape);
        Assert.That(Playback.IsFrameOnly.Value, Is.False);
        TakeAsked();

        TextBox prompt = _window.Window.GetVisualDescendants().OfType<AgentTabView>().Single().GetVisualDescendants().OfType<TextBox>().First(box => box.IsEffectivelyVisible);
        prompt.Focus();
        PressKey(PhysicalKey.Space);
        PressKey(PhysicalKey.ArrowRight);
        PressKey(PhysicalKey.P, RawInputModifiers.Alt);
        Assert.That(TakeAsked(), Is.Empty);
        Assert.That((Playback.IsPlaying.Value, Playback.IsFrameOnly.Value), Is.EqualTo((false, false)));
    }

    [AvaloniaTest]
    public async Task The_frame_can_take_the_whole_tab_where_a_click_plays()
    {
        await OpenAsync();
        var frame = View.FindControl<BitmapView>("FrameView")!;
        double before = frame.Bounds.Width;
        HeadlessTestHelpers.Click(View.FindControl<Button>("FrameOnlyButton")!);
        HeadlessTestHelpers.Render(3);
        Assert.That(Player.IsFrameOnly, Is.True);
        Assert.That(View.FindControl<ToolTabBar>("NoticeBar")!.IsVisible, Is.False);

        Panel viewport = View.FindControl<Panel>("Viewport")!;
        HeadlessTestHelpers.Click(viewport, new Point(viewport.Bounds.Width / 2, 20));
        await UntilAskedAsync("play");
        HeadlessTestHelpers.Click(viewport, new Point(viewport.Bounds.Width / 2, 20));
        await UntilAsync(() => There.Asked.Count == 2, "It plays on");

        HeadlessTestHelpers.Click(View.FindControl<Button>("FrameOnlyButton")!);
        HeadlessTestHelpers.Render(3);
        TakeAsked();
        // It is only there for the frame alone.
        HeadlessTestHelpers.Click(viewport, new Point(viewport.Bounds.Width / 2, 20));
        Assert.That(frame.Bounds.Width, Is.EqualTo(before));
        Assert.That(TakeAsked(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task The_resolution_is_the_one_over_there()
    {
        await OpenAsync();
        View.FindControl<ComboBox>("ResolutionBox")!.SelectedIndex = 1;
        await UntilAskedAsync("Half");
    }

    [AvaloniaTest]
    public async Task When_no_picture_comes_the_bar_says_so_and_offers_another_try()
    {
        await OpenAsync();
        Assert.That(ReadNotice(), Is.EqualTo(SyncStrings.ViewOnly));
        There.Fail("encoding-failed");
        string failed = string.Format(SyncStrings.Stream_Failed, StudioName);
        await UntilAsync(() => ReadNotice() == failed, "Nobody says so");
        Assert.That(Shown.Notice.Value!.IsCaution, Is.False, "The computer is there.");

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        There.Ready = ready.Task;
        HeadlessTestHelpers.Render();
        HeadlessTestHelpers.Click(View.FindControl<Button>("NoticeButton")!);
        await UntilAsync(() => ReadNotice() == string.Format(SyncStrings.Stream_Connecting, StudioName), "Nobody says that it is tried");
        ready.SetResult();
        await UntilAsync(() => ReadNotice() == SyncStrings.ViewOnly, "It still says so");
        await UntilShownAsync(2);
    }

    // Nobody needs it to look at the project.
    [AvaloniaTest]
    public async Task FFmpeg_is_asked_for_only_once_the_user_plays()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ffmpeg = new ExportPanelNoticesTests.MissingFFmpeg(release.Task);
        TestShell.Components.Register(ffmpeg);
        try
        {
            There.DecoderReady = Task.FromException(new FFmpegLibrariesNotFoundException("There is no FFmpeg."));
            await OpenAsync(connects: false);
            await UntilAsync(() => There.Asked.Contains("close"), "Nobody notices");
            Assert.That(ReadNotice(), Is.EqualTo(SyncStrings.ViewOnly));

            Playback.TogglePlaying();
            await UntilAsync(() => ReadNotice() == SyncStrings.Stream_NeedsFFmpeg, "Nobody says what is missing");
            Assert.That(Playback.IsPlaying.Value, Is.False);
            Assert.That(Shown.Notice.Value!.ActionText, Is.EqualTo(ExportStrings.Install));
            Shown.Notice.Value.Action!();
            await UntilAsync(() => Shown.Notice.Value?.ActionText == ExportStrings.Installing, "Nobody installs it");

            There.DecoderReady = Task.CompletedTask;
            release.SetResult();
            await UntilAsync(() => ReadNotice() == SyncStrings.ViewOnly, "It still says so");
            await UntilShownAsync(3);
            Assert.That(ffmpeg.Installations, Is.EqualTo(1));
        }
        finally
        {
            TestShell.Components.Unregister(ffmpeg);
        }
    }

    // The user can be faster than this computer finds out.
    [AvaloniaTest]
    public async Task FFmpeg_is_asked_for_also_when_the_user_has_played_at_once()
    {
        var decoder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        There.DecoderReady = decoder.Task;
        await OpenAsync(connects: false);
        Playback.TogglePlaying();
        Assert.That(Playback.IsPlaying.Value, Is.True);
        decoder.SetException(new FFmpegLibrariesNotFoundException("There is no FFmpeg."));
        await UntilAsync(() => ReadNotice() == SyncStrings.Stream_NeedsFFmpeg, "Nobody says what is missing");
        Assert.That(Playback.IsPlaying.Value, Is.False);
        Assert.That(There.Asked, Does.Not.Contain("play"));
    }

    [AvaloniaTest]
    public async Task The_timeline_shows_the_whole_scene_until_the_user_zooms()
    {
        await OpenAsync();
        await UntilFittedAsync();
        Operated.Show(CreateTimeline(48));
        await UntilAsync(() => Shown.Timeline.Scene.Duration.Value == MediaTime.FromSeconds(48), "The scene is not longer");
        await UntilFittedAsync();

        Shown.Timeline.Options.Value = Shown.Timeline.Options.Value with { Scale = 1 };
        Operated.Show(CreateTimeline(24));
        await UntilAsync(() => Shown.Timeline.Scene.Duration.Value == MediaTime.FromSeconds(24), "The scene is not shorter");
        Assert.That(Shown.Timeline.Options.Value.Scale, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task What_was_seen_last_stays_dimmed_while_the_computer_is_away()
    {
        There.Draw = static number =>
        {
            var black = new Bitmap(number, 1);
            black.GetPixelSpan<uint>().Fill(0xff000000);
            return black;
        };
        await OpenAsync();
        await UntilShownAsync(2);
        Assert.That(ReadCenter(), Is.EqualTo((0, 0, 0)));

        await _window.Studio.StopAsync();
        await UntilAsync(() => Shown.Notice.Value is { IsCaution: true }, "Nobody notices");
        Assert.That(ReadCenter().G, Is.InRange(100, 150), "It is half of the light ground behind it.");
        Assert.That(Playback.Frame.Value?.Value.Width, Is.EqualTo(2));
        Assert.That(Playback.PlayPause.CanExecute(), Is.False);
        // The frame there shows once the computer is back.
        TakeAsked();
        Press("PART_NextButton");
        Assert.That(Shown.Timeline.CurrentTime.Value.ToSeconds(), Is.EqualTo(1 / 30.0).Within(1e-6));
        await _window.Studio.StartAsync();
        await UntilAsync(() => There.Asked.Contains("seek 0.033"), "Nobody asks for the frame at the playhead");

        (int R, int G, int B) ReadCenter()
        {
            HeadlessTestHelpers.Render(3);
            Point center = HeadlessTestHelpers.Center(View.FindControl<BitmapView>("FrameView")!, _window.Window);
            using WriteableBitmap frame = _window.Window.CaptureRenderedFrame()!;
            return HeadlessTestHelpers.ReadPixel(frame, Avalonia.PixelPoint.FromPoint(center, frame.PixelSize.Width / _window.Window.ClientSize.Width));
        }
    }
}
