using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.PreviewStreaming;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Bitmap = Beutl.Media.Bitmap;
using PixelSize = Beutl.Media.PixelSize;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// The tab that plays a video file and lets one choose the part of it to use.
public sealed partial class FileBrowserPreviewTests
{
    private const string A = "a" + NumberedDecoder.Extension;
    private const string B = "b" + NumberedDecoder.Extension;

    [AvaloniaTest]
    public async Task The_space_bar_plays_a_video_beside_the_preview_and_leaves_the_focus()
    {
        using Screen screen = await Screen.OpenAsync("video-space");
        string layout = screen.Editor.DockHost.CaptureLayout().ToJsonString();
        screen.Click(A);
        screen.Press(Key.Space);
        VideoFilePreviewTabViewModel preview = await screen.ShownAsync(A);
        await HeadlessTestHelpers.WaitUntilAsync(() => preview.Position > 0 && preview.Frame.Value != null);
        BeutlToolDockable dockable = screen.Editor.DockHost.Factory.EnumerateTools().Single(tool => tool.ToolContext == preview);
        Assert.Multiple(() =>
        {
            Assert.That(preview.Header.Value, Is.EqualTo(A));
            Assert.That(preview.IsPlaying.Value, Is.True);
            Assert.That(preview.IsSelected.Value, Is.True);
            Assert.That(((Dock.Model.Core.IDock)dockable.Owner!).VisibleDockables!.OfType<PlayerToolDockable>(), Has.Exactly(1).Items);
            Assert.That(screen.BrowserView.IsKeyboardFocusWithin, Is.True);
            Assert.That(screen.Editor.Player.IsPlaybackActive, Is.False);
            Assert.That(screen.Editor.DockHost.CaptureLayout().ToJsonString(), Is.EqualTo(layout));
            Assert.That(TestShell.Extensions.AllExtensions, Has.None.TypeOf<VideoFilePreviewTabExtension>());
        });

        screen.Press(Key.Space);
        Assert.That(preview.IsPlaying.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task The_menu_previews_only_a_video()
    {
        using Tab tab = await OpenTabAsync("video-menu");
        Assert.That(Item("s.wav"), Is.Null);
        FAMenuFlyoutItem item = Item(A)!;
        Assert.That(item.Text, Is.EqualTo(Strings.Preview));
        item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        await ShownAsync(tab.Editor, A);

        FAMenuFlyoutItem? Item(string name)
            => tab.View.CreateFileMenu(tab.Browser, tab.Item(name), tab.Entry(name)).Items.OfType<FAMenuFlyoutItem>()
                .SingleOrDefault(entry => entry.Tag is "Preview");
    }

    [AvaloniaTest]
    public async Task A_double_click_previews_a_video_and_adds_any_other_file()
    {
        using Tab tab = await OpenTabAsync("video-double");
        HeadlessTestHelpers.DoubleClick(tab.Window, tab.At(tab.Entry("s.wav"), 0.5), ticks: 3);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.Editor.Scene.Children.Count == 1);
        Assert.That(Host(tab.Editor).Tab, Is.Null);

        HeadlessTestHelpers.DoubleClick(tab.Window, tab.At(tab.Entry(A), 0.5), ticks: 3);
        await ShownAsync(tab.Editor, A);
        Assert.That(tab.Editor.Scene.Children, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task The_one_tab_follows_the_video_that_is_selected()
    {
        using Tab tab = await OpenTabAsync("video-follow");
        tab.Click(tab.Entry(A));
        tab.Press(Key.Space, tab.Entry(A));
        VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, A);

        tab.Click(tab.Entry(B));
        Assert.That(await ShownAsync(tab.Editor, B), Is.SameAs(preview));
        Assert.That(preview.Header.Value, Is.EqualTo(B));

        tab.Click(tab.Entry("s.wav"));
        HeadlessTestHelpers.Settle();
        Assert.That(Path.GetFileName(preview.FilePath), Is.EqualTo(B));

        tab.Browser.SelectedItems.Clear();
        tab.Browser.SelectedItems.Add(tab.Item(A));
        tab.Browser.SelectedItems.Add(tab.Item("s.wav"));
        HeadlessTestHelpers.Settle();
        Assert.That(Path.GetFileName(preview.FilePath), Is.EqualTo(B));
    }

    [AvaloniaTest]
    public async Task The_keys_of_the_player_move_through_the_video()
    {
        using Screen screen = await Screen.OpenAsync("video-keys");
        VideoFilePreviewTabViewModel preview = await screen.PausedAsync(A);
        Part<Panel>(screen.View, "Viewport").Focus();
        screen.Press(Key.Right);
        Assert.That(preview.Position, Is.EqualTo(1));
        screen.Press(Key.Left);
        Assert.That(preview.Position, Is.Zero);
        preview.End.Execute();
        Assert.That(preview.Position, Is.EqualTo(NumberedDecoder.Frames - 1));
        preview.Start.Execute();
        Assert.That(preview.Position, Is.Zero);
        screen.Press(Key.OemQuestion);
        Assert.That(preview.IsLoopEnabled.Value, Is.True);
        screen.Press(Key.Space);
        Assert.That(preview.IsPlaying.Value, Is.True);
        screen.Press(Key.Space);
        Assert.Multiple(() =>
        {
            Assert.That(preview.IsPlaying.Value, Is.False);
            Assert.That(screen.Editor.Player.IsLoopEnabled.Value, Is.False);
            Assert.That(screen.Editor.Player.IsPlaybackActive, Is.False);
            Assert.That(screen.Editor.GetRequiredService<IEditorClock>().CurrentTime.Value, Is.EqualTo(MediaTime.Zero));
        });

        HeadlessTestHelpers.Click(Part<Button>(screen.View, "FrameOnlyButton"), ticks: 3);
        Assert.That(preview.IsFrameOnly.Value, Is.True);
        Part<Panel>(screen.View, "Viewport").Focus();
        screen.Press(Key.Escape);
        Assert.That(preview.IsFrameOnly.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task A_video_and_other_playback_stop_each_other()
    {
        using Tab tab = await OpenTabAsync("video-alone");
        tab.Browser.ToggleListening(tab.Item("s.wav"));
        tab.Browser.Preview(tab.Item(A));
        VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, A);
        Assert.That(_player.Playbacks[0].IsClosed, Is.True);

        // Real playback of a scene needs a sound device, so this one only looks like it.
        var playback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PlaybackOf(tab.Editor.Player) = playback.Task;
        tab.Editor.Player.IsPlaying.Value = true;
        try
        {
            TestShell.Editor.PlaybackStarted!(tab.Editor);
            Assert.That(preview.IsPlaying.Value, Is.False);

            preview.Play();
            await HeadlessTestHelpers.WaitUntilAsync(() => !tab.Editor.Player.IsPlaying.Value);
            Assert.That(preview.IsPlaying.Value, Is.True);
        }
        finally
        {
            playback.TrySetResult();
            await tab.Editor.Player.Pause();
        }

        // As a sound of the file tab does when it starts.
        Host(tab.Editor).Previews.PauseOthers!();
        Assert.That(preview.IsPlaying.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task A_video_is_closed_with_its_tab_and_before_it_is_renamed()
    {
        using Tab tab = await OpenTabAsync("video-close");
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.Item(A).Thumbnail.Value != null && tab.Item(B).Thumbnail.Value != null);
        tab.Browser.Preview(tab.Item(A));
        VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, A);
        await HeadlessTestHelpers.WaitUntilAsync(() => preview.Frame.Value != null);
        Assert.That(_videos.OpenReaders, Is.Positive);
        preview.Close();
        await Host(tab.Editor).WhenClosedAsync();
        Assert.That(Host(tab.Editor).Tab, Is.Null);
        await HeadlessTestHelpers.WaitUntilAsync(() => _videos.OpenReaders == 0);

        tab.Browser.Preview(tab.Item(A));
        preview = await ShownAsync(tab.Editor, A);
        await HeadlessTestHelpers.WaitUntilAsync(() => preview.Frame.Value != null);
        await tab.Browser.RenameItemAsync(tab.Item(A), "c" + NumberedDecoder.Extension);
        Assert.That(Host(tab.Editor).Tab, Is.Null);
        Assert.That(_videos.OpenReaders, Is.Zero);

        tab.Browser.Preview(tab.Item(B));
        preview = await ShownAsync(tab.Editor, B);
        await HeadlessTestHelpers.WaitUntilAsync(() => preview.Frame.Value != null);
        VideoFilePreviewHost host = Host(tab.Editor);
        await TestReset.ResetShellAsync();
        Assert.Multiple(() =>
        {
            Assert.That(host.Tab, Is.Null);
            Assert.That(host.WhenClosedAsync().IsCompleted, Is.True);
            Assert.That(_videos.OpenReaders, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task I_and_O_choose_the_part_to_use()
    {
        using Tab tab = await OpenTabAsync("video-mark");
        IProperty<TimeDisplayFormat> format = TestShell.Configuration.EditorConfig.TimeDisplayFormat;
        TimeDisplayFormat before = format.Value;
        format.Value = TimeDisplayFormat.Timecode;
        try
        {
            tab.Click(tab.Entry(A));
            tab.Press(Key.Space, tab.Entry(A));
            VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, A);
            preview.Pause();
            FileRangeLine line = Part<FileRangeLine>(tab.Entry(A), "PART_Range");
            Assert.That((preview.Range.Value!.Value.IsSet, preview.RangeText.Value, line.Range), Is.EqualTo((false, (string?)null, (VideoFileRange?)null)));

            preview.Seek(30);
            tab.Press(Key.I, tab.Entry(A));
            preview.Seek(89);
            tab.Press(Key.O, tab.Entry(A));
            Assert.Multiple(() =>
            {
                Assert.That((preview.Chosen.Start, preview.Chosen.End), Is.EqualTo((30, 90)));
                Assert.That(preview.Range.Value!.Value.IsSet, Is.True);
                Assert.That(preview.RangeText.Value, Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VideoFile_UsedRange, "00:00:02:00")));
                Assert.That(line.Range, Is.EqualTo(preview.Chosen));
            });
            format.Value = TimeDisplayFormat.Frames;
            Assert.That(preview.RangeText.Value, Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VideoFile_UsedRange, "60")));

            // Each file keeps its own.
            await preview.Load(tab.Item(B).FullPath);
            Assert.That(preview.Chosen.IsWhole, Is.True);
            await preview.Load(tab.Item(A).FullPath);
            preview.Pause();
            Assert.That((preview.Chosen.Start, preview.Chosen.End), Is.EqualTo((30, 90)));

            preview.Seek(120);
            preview.MarkStart();
            Assert.That((preview.Chosen.Start, preview.Chosen.End), Is.EqualTo((120, NumberedDecoder.Frames)));
            preview.Seek(60);
            preview.MarkEnd();
            Assert.That((preview.Chosen.Start, preview.Chosen.End), Is.EqualTo((0, 61)));
            preview.MarkStart();
            Assert.That((preview.Chosen.Start, preview.Chosen.End), Is.EqualTo((60, 61)));

            VideoFileRanges ranges = tab.Editor.GetRequiredService<VideoFileRanges>();
            string path = preview.FilePath;
            await TestReset.ResetShellAsync();
            Assert.That(ranges.Find(path), Is.Null);
        }
        finally
        {
            format.Value = before;
        }
    }

    [AvaloniaTest]
    public async Task The_handles_of_the_bar_are_dragged()
    {
        using Screen screen = await Screen.OpenAsync("video-drag");
        VideoFilePreviewTabViewModel preview = await screen.PausedAsync(A);
        PlayerSeekBar bar = screen.View.GetVisualDescendants().OfType<PlayerSeekBar>().Single();
        screen.Drag(bar, bar.GetHandleX(true), bar.Bounds.Width / 4);
        Assert.That(preview.Chosen.Start, Is.InRange(50, 100));
        Assert.That(preview.Position, Is.EqualTo(preview.Chosen.Start));

        screen.Drag(bar, bar.GetHandleX(false), bar.Bounds.Width / 2);
        Assert.That(preview.Chosen.Last, Is.InRange(120, 180));
        Assert.That(preview.Position, Is.EqualTo(preview.Chosen.Last));

        // It stops at the other one.
        screen.Drag(bar, bar.GetHandleX(false), 0);
        Assert.That(preview.Chosen.Last, Is.EqualTo(preview.Chosen.Start));
    }

    [AvaloniaTest]
    public async Task A_narrow_tab_leaves_out_the_length()
    {
        using Tab tab = await OpenTabAsync("video-narrow");
        tab.Browser.Preview(tab.Item(A));
        VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, A);
        preview.Pause();
        preview.Seek(30);
        preview.MarkStart();
        using var view = new VideoFilePreviewTabView { DataContext = preview };
        var window = new Window { Content = view, Width = 1200, Height = 500 };
        window.Show();
        HeadlessTestHelpers.Render(3);
        PlayerFooterSide side = Part<PlayerFooterSide>(view, "FooterSide");
        Assert.That(side.LeavesOutFirst, Is.False);
        window.Width = 520;
        HeadlessTestHelpers.Render(3);
        Assert.That(side.LeavesOutFirst, Is.True);
        window.Close();
    }

    [AvaloniaTest]
    public async Task Only_a_loop_keeps_to_the_chosen_part()
    {
        using Tab tab = await OpenTabAsync("video-loop");
        tab.Browser.Preview(tab.Item(A));
        VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, A);
        preview.Pause();
        preview.Seek(280);
        preview.MarkStart();
        preview.Seek(289);
        preview.MarkEnd();

        preview.Seek(285);
        preview.Play();
        await HeadlessTestHelpers.WaitUntilAsync(() => !preview.IsPlaying.Value);
        Assert.That(preview.Position, Is.EqualTo(NumberedDecoder.Frames - 1));

        var seen = new List<MediaTime>();
        preview.IsLoopEnabled.Value = true;
        using (preview.CurrentTime.Subscribe(seen.Add))
        {
            seen.Clear();
            preview.Play();
            await HeadlessTestHelpers.WaitUntilAsync(() => seen.Zip(seen.Skip(1)).Any(pair => pair.Second < pair.First));
            preview.Pause();
        }

        Assert.That(seen, Has.All.InRange(MediaTime.FromFrames(280, new Rational(30)), MediaTime.FromFrames(289, new Rational(30))));
    }

    [AvaloniaTest]
    public async Task Adding_puts_the_chosen_part_at_the_playhead_and_moves_on()
    {
        var decoder = new SoundingDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            const string name = "v" + SoundingDecoder.Extension;
            using Screen screen = await Screen.OpenAsync("video-add", name);
            VideoFilePreviewTabViewModel preview = await screen.PausedAsync(name);
            IEditorClock clock = screen.Editor.GetRequiredService<IEditorClock>();
            clock.Seek(MediaTime.FromSeconds(1));
            preview.Seek(30);
            preview.MarkStart();
            preview.Seek(89);
            preview.MarkEnd();
            int undone = screen.Editor.HistoryManager.UndoCount;

            HeadlessTestHelpers.Click(Part<Button>(screen.View, "AddButton"), ticks: 3);
            await HeadlessTestHelpers.WaitUntilAsync(() => clock.CurrentTime.Value == MediaTime.FromSeconds(3));
            Element[] added = [.. screen.Editor.Scene.Children];
            Assert.Multiple(() =>
            {
                Assert.That(added.Select(element => element.Start.Value), Is.All.EqualTo(MediaTime.FromSeconds(1)));
                Assert.That(added.Select(element => element.Length.Value), Is.All.EqualTo(MediaTime.FromSeconds(2)));
                Assert.That(added.SelectMany(element => element.Objects).OfType<SourceVideo>().Single().OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
                Assert.That(added.SelectMany(element => element.Objects).OfType<SourceSound>().Single().OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
                Assert.That(screen.Editor.HistoryManager.UndoCount, Is.EqualTo(undone + 1));
                Assert.That(Host(screen.Editor).Shows(preview.FilePath), Is.True);
            });

            // Without a part, all of it.
            preview.Seek(0);
            preview.MarkStart();
            preview.Seek(SoundingDecoder.Frames - 1);
            preview.MarkEnd();
            Part<Panel>(screen.View, "Viewport").Focus();
            screen.Press(Key.Enter);
            await HeadlessTestHelpers.WaitUntilAsync(() => clock.CurrentTime.Value == MediaTime.FromSeconds(13));
            Assert.That(screen.Editor.Scene.Children.Except(added).Select(element => element.Start.Value), Is.All.EqualTo(MediaTime.FromSeconds(3)));
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task The_file_tab_adds_the_chosen_part_too()
    {
        using Tab tab = await OpenTabAsync("video-file-add");
        tab.Editor.GetRequiredService<VideoFileRanges>().Set(tab.Item(A).FullPath, new VideoFileRange(60, 90, NumberedDecoder.Frames, new Rational(30)));
        await tab.Browser.AddAsync([tab.Item(A)], tab.View, null!);
        Element added = tab.Editor.Scene.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(added.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(added.Objects.OfType<SourceVideo>().Single().OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [AvaloniaTest]
    public async Task The_sound_of_a_video_is_heard_and_leads_the_pictures()
    {
        var decoder = new SoundingDecoder();
        var previews = TestShell.MainViewModel.AppServices.GetRequiredService<VideoFilePreviews>();
        var sinks = new ConcurrentQueue<Sink>();
        TestShell.Decoders.Register(decoder);
        previews.OpenSound = () =>
        {
            var sink = new Sink();
            sinks.Enqueue(sink);
            return new PreviewSoundDevice(sink);
        };
        try
        {
            const string name = "v" + SoundingDecoder.Extension;
            using Tab tab = await Tab.OpenAsync("video-sound", root => File.WriteAllBytes(Path.Combine(root, name), [0]));
            tab.Browser.Preview(tab.Item(name));
            VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, name);
            await HeadlessTestHelpers.WaitUntilAsync(() => sinks.TryPeek(out Sink? first) && first.Left.Length > 0);
            Sink sink = sinks.Single();
            Assert.That(sink.Left.Max(), Is.EqualTo(0.5f).Within(0.01f));
            Assert.That(preview.Position, Is.Zero);

            sink.PlayTo(sink.Left.Length / 2);
            await HeadlessTestHelpers.WaitUntilAsync(() => preview.Position > 0);
            preview.Pause();
            await HeadlessTestHelpers.WaitUntilAsync(() => sink.HasStopped);
        }
        finally
        {
            previews.OpenSound = () => null;
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task A_video_that_opens_after_its_scene_was_left_stays_paused()
    {
        using Tab tab = await OpenTabAsync("video-left");
        tab.Browser.Preview(tab.Item(A));
        VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, A);
        Task loading = preview.Load(tab.Item(B).FullPath);
        await TestShell.OpenNewSceneAsync("video-left-other", reset: false);
        await loading;
        Assert.Multiple(() =>
        {
            Assert.That(preview.IsLoaded.Value, Is.True);
            Assert.That(preview.IsPlaying.Value, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task The_range_of_a_replaced_file_is_not_used()
    {
        using Tab tab = await OpenTabAsync("video-replaced");
        VideoFileRanges ranges = tab.Editor.GetRequiredService<VideoFileRanges>();
        string path = tab.Item(A).FullPath;
        ranges.Set(path, new VideoFileRange(200, 400, 600, new Rational(30)));
        await tab.Browser.AddAsync([tab.Item(A)], tab.View, null!);
        Assert.That(tab.Editor.Scene.Children.Single().Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));

        tab.Browser.Preview(tab.Item(A));
        VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, A);
        Assert.Multiple(() =>
        {
            Assert.That(preview.Chosen.IsWhole, Is.True);
            Assert.That(ranges.Find(path), Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task Closing_a_file_waits_for_it_after_another_was_shown()
    {
        var decoder = new SoundingDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            const string name = "v" + SoundingDecoder.Extension;
            using Tab tab = await Tab.OpenAsync("video-release", root =>
            {
                File.WriteAllBytes(Path.Combine(root, name), [0]);
                File.WriteAllBytes(Path.Combine(root, A), [0]);
            });
            await HeadlessTestHelpers.WaitUntilAsync(() => tab.Item(name).Thumbnail.Value != null);
            string path = tab.Item(name).FullPath;
            tab.Browser.Preview(tab.Item(name));
            VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, name);
            decoder.Hold.Reset();
            await HeadlessTestHelpers.WaitUntilAsync(() => decoder.IsHeld);

            _ = preview.Load(tab.Item(A).FullPath);
            Task closing = Host(tab.Editor).CloseAsync(file => file == path);
            Assert.That(closing.IsCompleted, Is.False);
            decoder.Hold.Set();
            await closing;
            Assert.That(decoder.OpenReaders, Is.Zero);
        }
        finally
        {
            decoder.Hold.Set();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task A_held_enter_key_adds_once()
    {
        using Tab tab = await OpenTabAsync("video-held");
        tab.Click(tab.Entry(A));
        tab.Press(Key.Space, tab.Entry(A));
        VideoFilePreviewTabViewModel preview = await ShownAsync(tab.Editor, A);
        for (int i = 0; i < 3; i++) tab.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
        tab.Window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
        // Comes after those.
        await preview.AddAsync();
        Assert.That(tab.Editor.Scene.Children, Has.Count.EqualTo(2));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_playbackTask")]
    private static extern ref Task PlaybackOf(PlayerViewModel player);

    private static Task<Tab> OpenTabAsync(string name) => Tab.OpenAsync(name, root =>
    {
        File.WriteAllBytes(Path.Combine(root, A), [0]);
        File.WriteAllBytes(Path.Combine(root, B), [0]);
        WriteWave(Path.Combine(root, "s.wav"), 1);
    });

    private static VideoFilePreviewHost Host(EditViewModel editor) => editor.GetRequiredService<VideoFilePreviewHost>();

    private static async Task<VideoFilePreviewTabViewModel> ShownAsync(EditViewModel editor, string name)
    {
        await HeadlessTestHelpers.WaitUntilAsync(() => Host(editor).Tab is { IsLoaded.Value: true } tab && Path.GetFileName(tab.FilePath) == name);
        return Host(editor).Tab!;
    }

    // The whole editor, with the file tab in it.
    private sealed class Screen(EditViewModel editor, Window window, FileBrowserTabViewModel browser) : IDisposable
    {
        public EditViewModel Editor => editor;

        public FileBrowserTabView BrowserView => window.GetVisualDescendants().OfType<FileBrowserTabView>().First(view => view.DataContext == browser);

        public VideoFilePreviewTabView View => window.GetVisualDescendants().OfType<VideoFilePreviewTabView>().Single();

        public static async Task<Screen> OpenAsync(string name, string file = A)
        {
            EditViewModel editor = (await TestShell.OpenNewSceneAsync(name)).Editor;
            File.WriteAllBytes(Path.Combine(TestShell.ProjectRoot(editor), file), [0]);
            var window = new Window { Content = new EditorHostView { DataContext = editor }, Width = 1440, Height = 900 };
            ToolTip.SetServiceEnabled(window, false);
            window.Show();
            HeadlessTestHelpers.Render(3);
            FileBrowserTabViewModel browser = editor.FindToolTab<FileBrowserTabViewModel>() ?? new FileBrowserTabViewModel(editor);
            editor.OpenToolTab(browser);
            browser.ShowProject(null);
            browser.Refresh();
            await HeadlessTestHelpers.WaitUntilAsync(() => browser.MediaFileItems.Any(item => item.FileName == file) && !browser.IsLoadingMediaFiles.Value);
            HeadlessTestHelpers.Render(3);
            return new Screen(editor, window, browser);
        }

        public Task<VideoFilePreviewTabViewModel> ShownAsync(string name) => FileBrowserPreviewTests.ShownAsync(editor, name);

        public async Task<VideoFilePreviewTabViewModel> PausedAsync(string name)
        {
            browser.Preview(browser.MediaFileItems.Single(item => item.FileName == name));
            VideoFilePreviewTabViewModel preview = await ShownAsync(name);
            preview.Pause();
            preview.Seek(0);
            await HeadlessTestHelpers.WaitUntilAsync(() => window.GetVisualDescendants().OfType<VideoFilePreviewTabView>().Any());
            HeadlessTestHelpers.Render(3);
            return preview;
        }

        public void Click(string name)
            => HeadlessTestHelpers.Click(
                BrowserView.GetVisualDescendants().OfType<FileEntryControl>().Single(entry => entry.Item?.FileName == name && entry.IsEffectivelyVisible),
                ticks: 3);

        public void Press(Key key)
        {
            window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
            HeadlessTestHelpers.Render(3);
        }

        public void Drag(Control control, double from, double to)
        {
            Point At(double x) => control.TranslatePoint(new Point(x, control.Bounds.Height / 2), window)!.Value;
            window.MouseMove(At(from));
            window.MouseDown(At(from), MouseButton.Left);
            window.MouseMove(At(to), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(to), MouseButton.Left);
            HeadlessTestHelpers.Render(3);
        }

        public void Dispose()
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Ten seconds of video with a steady sound.
    private sealed class SoundingDecoder : IDecoderInfo
    {
        public const string Extension = ".sounding";
        public const int Frames = 300;

        private int _open;

        public string Name => "Sounding";

        // Pictures wait for this.
        public ManualResetEventSlim Hold { get; } = new(true);

        public volatile bool IsHeld;

        public int OpenReaders => Volatile.Read(ref _open);

        public MediaReader? Open(string file, MediaOptions options)
        {
            if (!file.EndsWith(Extension, StringComparison.Ordinal)) return null;

            Interlocked.Increment(ref _open);
            return new Reader(this, options.StreamsToLoad.HasFlag(MediaMode.Video), options.StreamsToLoad.HasFlag(MediaMode.Audio));
        }

        public IEnumerable<string> VideoExtensions() => [Extension];

        public IEnumerable<string> AudioExtensions() => [];

        private sealed class Reader(SoundingDecoder owner, bool hasVideo, bool hasAudio) : MediaReader
        {
            private int _disposed;

            public override VideoStreamInfo VideoInfo { get; } = new("test", Frames, new PixelSize(160, 90), new Rational(30));

            public override AudioStreamInfo AudioInfo { get; } = new("test", new Rational(10, 1), 44100, 2);

            public override bool HasVideo => hasVideo;

            public override bool HasAudio => hasAudio;

            public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
            {
                if (!owner.Hold.IsSet)
                {
                    owner.IsHeld = true;
                    owner.Hold.Wait(TestLimits.Hang);
                }

                image = Ref<Bitmap>.Create(new Bitmap(160, 90));
                return true;
            }

            public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
            {
                sound = new AudioBuffer(44100, 2, length);
                sound.GetChannelData(0).Fill(0.5f);
                sound.GetChannelData(1).Fill(0.5f);
                return true;
            }

            protected override void Dispose(bool disposing)
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Decrement(ref owner._open);
                base.Dispose(disposing);
            }
        }
    }
}
