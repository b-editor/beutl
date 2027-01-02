using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.PreviewStreaming;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.HeadlessUITests;

// What the file tab lets one hear and see of a file before it is on the timeline.
[TestFixture, NonParallelizable]
public sealed partial class FileBrowserPreviewTests
{
    private const int Rate = 8000;

    private readonly FakePlayer _player = new();
    private readonly NumberedDecoder _videos = new();

    [SetUp]
    public void SetUp()
    {
        _player.Playbacks.Clear();
        ((TestApp)Application.Current!).SoundPlayer = _player;
        TestShell.Decoders.Register(_videos);
    }

    [TearDown]
    public void TearDown()
    {
        TestShell.Decoders.Unregister(_videos);
        ((TestApp)Application.Current!).SoundPlayer = null;
    }

    [AvaloniaTest]
    public async Task A_sound_shows_how_loud_it_is_along_its_length()
    {
        using Tab tab = await Tab.OpenAsync("preview-bars", root => WriteWave(Path.Combine(root, "fade.wav"), 2, at => at < 1 ? 0.1 : 0.8));
        FileSystemItemViewModel item = tab.Item("fade.wav");
        await HeadlessTestHelpers.WaitUntilAsync(() => item.SoundPeaks.Value != null);
        HeadlessTestHelpers.Render(3);
        float[] peaks = item.SoundPeaks.Value!;
        FileEntryControl entry = tab.Entry("fade.wav");
        Assert.Multiple(() =>
        {
            Assert.That(peaks[..(peaks.Length / 2 - 1)], Has.All.EqualTo(0.1f).Within(0.02f));
            Assert.That(peaks[(peaks.Length / 2 + 1)..], Has.All.EqualTo(0.8f).Within(0.02f));
            Assert.That(Part<SoundBars>(entry, "PART_Bars").IsEffectivelyVisible, Is.True);
            Assert.That(Part<Control>(entry, "PART_Icon").IsEffectivelyVisible, Is.False);
        });

        // A warning takes its place once the file is gone.
        item.Entry = item.Entry with { IsMissing = true };
        entry.ShowUse();
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(Part<SoundBars>(entry, "PART_Bars").Opacity, Is.Zero);
            Assert.That(Part<Control>(entry, "PART_Warning").IsEffectivelyVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task The_button_and_the_space_bar_play_a_sound_and_stop_it()
    {
        using Tab tab = await Tab.OpenAsync("preview-listen", root =>
        {
            WriteWave(Path.Combine(root, "a.wav"), 1);
            WriteWave(Path.Combine(root, "b.wav"), 1);
        });
        FileEntryControl a = tab.Entry("a.wav"), b = tab.Entry("b.wav");
        Button button = Part<Button>(a, "PART_ListenButton");
        Assert.That(button.IsEffectivelyVisible, Is.False);
        tab.Hover(a);
        Assert.Multiple(() =>
        {
            Assert.That(button.IsEffectivelyVisible, Is.True);
            Assert.That(AutomationProperties.GetName(button), Is.EqualTo(Strings.FileBrowser_Listen));
        });

        tab.Click(button);
        Playback first = _player.Playbacks.Single();
        first.Progress = 0.5;
        // It can be stopped wherever the pointer is.
        tab.Hover(b);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(Path.GetFileName(first.Path), Is.EqualTo("a.wav"));
            Assert.That(button.IsEffectivelyVisible, Is.True);
            Assert.That(AutomationProperties.GetName(button), Is.EqualTo(Strings.Stop));
            Assert.That(Part<SoundBars>(a, "PART_Bars").Progress, Is.EqualTo(0.5));
        });

        // Another one takes its place.
        tab.Press(Key.Space, b);
        Assert.Multiple(() =>
        {
            Assert.That(first.IsClosed, Is.True);
            Assert.That(_player.Playbacks.Select(playback => Path.GetFileName(playback.Path)), Is.EqualTo(new[] { "a.wav", "b.wav" }));
            Assert.That(Part<SoundBars>(a, "PART_Bars").Progress, Is.Null);
        });

        tab.Press(Key.Space, b);
        Assert.Multiple(() =>
        {
            Assert.That(_player.Playbacks[1].IsClosed, Is.True);
            Assert.That(_player.Playbacks, Has.Count.EqualTo(2));
            Assert.That(b.Classes, Does.Not.Contain(":heard"));
        });

        // A key that is held down counts once. The end of the sound stops it too.
        for (int i = 0; i < 3; i++) tab.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
        tab.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
        Assert.That(_player.Playbacks, Has.Count.EqualTo(3));
        Assert.That(_player.Playbacks[2].IsClosed, Is.False);
        _player.Playbacks[2].End();
        await HeadlessTestHelpers.WaitUntilAsync(() => !b.Classes.Contains(":heard"));
    }

    [AvaloniaTest]
    public async Task The_menu_plays_only_what_is_a_sound()
    {
        using Tab tab = await Tab.OpenAsync("preview-menu", root =>
        {
            WriteWave(Path.Combine(root, "a.wav"), 1);
            File.WriteAllBytes(Path.Combine(root, "v" + NumberedDecoder.Extension), [0]);
        });
        Assert.Multiple(() =>
        {
            Assert.That(Listen("v" + NumberedDecoder.Extension), Is.Null);
            Assert.That(Listen("a.wav")?.Text, Is.EqualTo(Strings.FileBrowser_Listen));
        });

        tab.Browser.ToggleListening(tab.Item("a.wav"));
        Assert.That(Listen("a.wav")?.Text, Is.EqualTo(Strings.Stop));

        FAMenuFlyoutItem? Listen(string name)
            => tab.View.CreateFileMenu(tab.Browser, tab.Item(name), tab.Entry(name)).Items.OfType<FAMenuFlyoutItem>()
                .SingleOrDefault(item => item.Tag is "Listen");
    }

    [AvaloniaTest]
    public async Task A_sound_stops_when_its_button_goes_and_when_the_scene_plays()
    {
        using Tab tab = await Tab.OpenAsync("preview-stop", root => WriteWave(Path.Combine(root, "a.wav"), 1));
        FileSystemItemViewModel item = tab.Item("a.wav");
        tab.Browser.ToggleListening(item);
        tab.Browser.SearchText.Value = "nothing";
        Assert.That(_player.Playbacks[0].IsClosed, Is.True, "It is not listed any more.");

        tab.Browser.SearchText.Value = "";
        tab.Browser.ToggleListening(item);
        tab.Browser.ShowPlaces();
        Assert.That(_player.Playbacks[1].IsClosed, Is.True, "Another page is open.");

        tab.Browser.ToggleListening(item);
        TestShell.Editor.PlaybackStarted!(tab.Editor);
        await HeadlessTestHelpers.WaitUntilAsync(() => _player.Playbacks[2].IsClosed && tab.Browser.GetPlayback(item) is null);

        // A tree gives way to the list of what is found.
        tab.Browser.RootPath.Value = tab.Root;
        tab.Browser.ViewMode.Value = FileBrowserViewMode.Tree;
        HeadlessTestHelpers.Render(3);
        tab.Browser.ToggleListening(tab.Browser.TreeRootItems.Single(entry => entry.FileName == "a.wav"));
        tab.Browser.Refresh();
        HeadlessTestHelpers.Render(3);
        Assert.That(_player.Playbacks[3].IsClosed, Is.False);
        tab.Browser.SearchText.Value = "nothing";
        Assert.That(_player.Playbacks[3].IsClosed, Is.True);

        // In the tree itself, the file can go.
        tab.Browser.SearchText.Value = "";
        tab.Browser.ToggleListening(tab.Browser.TreeRootItems.Single(entry => entry.FileName == "a.wav"));
        _player.Playbacks[4].LetGo();
        File.Delete(item.FullPath);
        await HeadlessTestHelpers.WaitUntilAsync(() => _player.Playbacks[4].IsClosed);
    }

    // The file of one is in a folder that goes. It is played by another tab.
    [AvaloniaTest]
    public async Task Only_a_sound_that_is_affected_stops_for_a_file_operation()
    {
        using Tab tab = await Tab.OpenAsync("preview-affected", root =>
        {
            WriteWave(Path.Combine(root, "a.wav"), 1);
            WriteWave(Path.Combine(root, "b.wav"), 1);
            WriteWave(Path.Combine(Directory.CreateDirectory(Path.Combine(root, "sounds")).FullName, "c.wav"), 1);
        });
        tab.Browser.ToggleListening(tab.Item("a.wav"));
        await tab.Browser.RenameItemAsync(tab.Item("b.wav"), "d.wav");
        Assert.That(_player.Playbacks[0].IsClosed, Is.False);

        using var other = new FileBrowserTabViewModel(tab.Editor);
        other.RootPath.Value = tab.Root;
        tab.Browser.ToggleListening(tab.Item("c.wav"));
        await other.RenameItemAsync(other.Items.Single(item => item.FileName == "sounds"), "noises");
        Assert.Multiple(() =>
        {
            Assert.That(_player.Playbacks[1].IsClosed, Is.True);
            Assert.That(File.Exists(Path.Combine(tab.Root, "noises", "c.wav")), Is.True);
        });
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.Browser.ListeningPath is null);
    }

    [AvaloniaTest]
    public async Task A_rename_can_change_only_the_case_of_a_name()
    {
        using Tab tab = await Tab.OpenAsync("preview-case", root =>
        {
            WriteWave(Path.Combine(root, "clip.wav"), 1);
            Directory.CreateDirectory(Path.Combine(root, "sounds"));
        });
        using var other = new FileBrowserTabViewModel(tab.Editor);
        other.RootPath.Value = tab.Root;

        await tab.Browser.RenameItemAsync(tab.Item("clip.wav"), "Clip.wav").WaitAsync(TestLimits.Hang);
        await other.RenameItemAsync(other.Items.Single(item => item.FileName == "sounds"), "Sounds").WaitAsync(TestLimits.Hang);

        Assert.That(Directory.GetFileSystemEntries(tab.Root).Select(Path.GetFileName), Is.SupersetOf(new[] { "Clip.wav", "Sounds" }));
    }

    // Its picture is still being read.
    [AvaloniaTest]
    [Platform("Win")]
    public async Task A_file_that_is_about_to_be_closed_is_renamed_then()
    {
        using Tab tab = await Tab.OpenAsync("preview-wait", root => WriteWave(Path.Combine(root, "a.wav"), 1));
        FileSystemItemViewModel item = tab.Item("a.wav");
        await HeadlessTestHelpers.WaitUntilAsync(() => item.SoundPeaks.Value != null);
        FileStream reading = File.OpenRead(item.FullPath);
        Task renaming = tab.Browser.RenameItemAsync(item, "b.wav");
        Assert.That(renaming.IsCompleted, Is.False);
        await reading.DisposeAsync();
        await renaming;
        Assert.That(File.Exists(Path.Combine(tab.Root, "b.wav")), Is.True);
    }

    [AvaloniaTest]
    public async Task A_file_is_closed_before_it_is_renamed_or_deleted()
    {
        using Tab tab = await Tab.OpenAsync("preview-close", root => WriteWave(Path.Combine(root, "a.wav"), 1));
        tab.Browser.ToggleListening(tab.Item("a.wav"));
        await tab.Browser.RenameItemAsync(tab.Item("a.wav"), "b.wav");
        Assert.Multiple(() =>
        {
            Assert.That(_player.Playbacks[0].IsClosed, Is.True);
            Assert.That(File.Exists(Path.Combine(tab.Root, "b.wav")), Is.True);
        });

        tab.Browser.Refresh();
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.Browser.MediaFileItems.Any(item => item.FileName == "b.wav"));
        FileSystemItemViewModel renamed = tab.Item("b.wav");
        tab.Browser.ToggleListening(renamed);
        tab.Browser.MoveToTrashAsync = path =>
        {
            Assert.That(_player.Playbacks[1].IsClosed, Is.True);
            // The pointer is still over the file, or the key still down.
            tab.Browser.ToggleListening(renamed);
            File.Delete(path);
            return Task.FromResult(FileTrashResult.Moved);
        };
        await tab.Browser.DeleteItemsAsync([renamed]);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(renamed.FullPath), Is.False);
            Assert.That(_player.Playbacks, Has.Count.EqualTo(2));
        });
    }

    [AvaloniaTest]
    public async Task The_pointer_goes_through_the_pictures_of_a_video()
    {
        string name = "v" + NumberedDecoder.Extension;
        using Tab tab = await Tab.OpenAsync("preview-scrub", root => File.WriteAllBytes(Path.Combine(root, name), [0]));
        FileSystemItemViewModel item = tab.Item(name);
        await HeadlessTestHelpers.WaitUntilAsync(() => item.Thumbnail.Value != null);
        HeadlessTestHelpers.Render(3);
        FileEntryControl entry = tab.Entry(name);
        Control area = Part<Control>(entry, "PART_ScrubArea"), line = Part<Control>(entry, "PART_ScrubLine");
        Assert.That(line.IsEffectivelyVisible, Is.False);

        foreach (double position in new[] { 0.25, 0.75 })
        {
            tab.Move(area, position);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => item.ScrubbedPicture.Value != null && Math.Abs((_videos.Read.LastOrDefault() / (double)(NumberedDecoder.Frames - 1)) - position) < 0.03);
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(line.IsEffectivelyVisible, Is.True);
                Assert.That(line.TranslatePoint(default, area)!.Value.X / area.Bounds.Width, Is.EqualTo(position).Within(0.03));
            });
        }

        // The first picture comes back, and the file and the pictures are let go of.
        Avalonia.Media.Imaging.Bitmap last = item.ScrubbedPicture.Value!;
        tab.Window.MouseMove(new Point(1, 1));
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(item.ScrubbedPicture.Value, Is.Null);
            Assert.That(line.IsEffectivelyVisible, Is.False);
        });
        await HeadlessTestHelpers.WaitUntilAsync(() => _videos.OpenReaders == 0 && IsDisposed(last));

        // A press is for a click or a drag.
        tab.Move(area, 0.5);
        await HeadlessTestHelpers.WaitUntilAsync(() => item.ScrubbedPicture.Value != null);
        tab.Window.MouseDown(tab.At(area, 0.5), MouseButton.Left);
        tab.Window.MouseMove(tab.At(area, 0.52), RawInputModifiers.LeftMouseButton);
        HeadlessTestHelpers.Render(3);
        Assert.That(item.ScrubbedPicture.Value, Is.Null);
        tab.Window.MouseUp(tab.At(area, 0.52), MouseButton.Left);
    }

    [Test]
    public async Task A_pointer_that_only_passes_opens_no_video()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"pass-{Guid.NewGuid():N}{NumberedDecoder.Extension}");
        File.WriteAllBytes(path, [0]);
        var decoders = new DecoderRegistry(new());
        var videos = new NumberedDecoder();
        decoders.Register(videos);
        var scrubber = new VideoScrubber(decoders, path, 256, _ => Assert.Fail("Nothing is to be shown."), rest: TestLimits.Hang);
        scrubber.Seek(0.5);
        await scrubber.DisposeAsync();
        Assert.That(videos.Opened, Is.Zero);
        File.Delete(path);
    }

    [Test]
    public async Task A_file_is_played_to_its_end_in_stereo()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"play-{Guid.NewGuid():N}.wav");
        WriteWave(path, 1.5, _ => 0.5);
        try
        {
            var sink = new Sink();
            var player = new SoundFilePlayer(CreateDecoders(), open: () => new PreviewSoundDevice(sink));
            await using ISoundFilePlayback playback = player.Play(path);
            Assert.That(playback.Progress, Is.Zero);
            sink.PlayTo(Rate * 3 / 4);
            Assert.That(await TestLimits.UntilAsync(() => playback.Progress >= 0.5), Is.True);
            Assert.That(playback.Completion.IsCompleted, Is.False);
            sink.PlayTo(Rate * 2);
            await playback.Completion.WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(sink.Rates, Is.EqualTo(new[] { Rate }));
                Assert.That(sink.Left.Take((int)(Rate * 1.5)), Has.All.EqualTo(0.5f).Within(0.01f));
                Assert.That(sink.Left.Skip((int)(Rate * 1.5)), Has.All.Zero);
                Assert.That(sink.Right, Is.EqualTo(sink.Left));
                Assert.That(sink.HasStopped, Is.True);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    // As from another tab.
    [Test]
    public async Task A_sound_ends_the_one_that_was_played_before_it()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"two-{Guid.NewGuid():N}.wav");
        WriteWave(path, 30);
        var sinks = new ConcurrentQueue<Sink>();
        var player = new SoundFilePlayer(CreateDecoders(), open: () =>
        {
            var sink = new Sink();
            sinks.Enqueue(sink);
            return new PreviewSoundDevice(sink);
        });
        ISoundFilePlayback first = player.Play(path);
        Assert.That(await TestLimits.UntilAsync(() => sinks.Count == 1), Is.True);
        ISoundFilePlayback second = player.Play(path);
        await first.Completion.WaitAsync(TestLimits.Hang);
        Assert.Multiple(() =>
        {
            Assert.That(sinks.First().HasStopped, Is.True);
            Assert.That(second.Completion.IsCompleted, Is.False);
        });
        await first.DisposeAsync();
        await second.DisposeAsync();
        File.Delete(path);
    }

    [Test]
    public async Task A_file_is_closed_once_its_playback_is_disposed()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"stop-{Guid.NewGuid():N}.wav");
        WriteWave(path, 30);
        var sink = new Sink();
        ISoundFilePlayback playback = new SoundFilePlayer(CreateDecoders(), open: () => new PreviewSoundDevice(sink)).Play(path);
        sink.PlayTo(Rate);
        Assert.That(await TestLimits.UntilAsync(() => playback.Progress > 0), Is.True);
        await playback.DisposeAsync();
        Assert.That(sink.HasStopped, Is.True);
        File.Delete(path);

        // What cannot be played says so.
        ISoundFilePlayback missing = new SoundFilePlayer(CreateDecoders(), open: () => new PreviewSoundDevice(new Sink())).Play(path);
        Assert.That(async () => await missing.Completion, Throws.Exception);
        await missing.DisposeAsync();
    }

    private static bool IsDisposed(Avalonia.Media.Imaging.Bitmap picture)
    {
        try
        {
            return picture.PixelSize == default;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static DecoderRegistry CreateDecoders()
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(BuiltInDecoders.Wave);
        return decoders;
    }

    private static T Part<T>(Visual entry, string name)
        where T : Control
        => entry.GetVisualDescendants().OfType<T>().Single(part => part.Name == name);

    // A tone of 440 Hz, or what level gives for each second, in one channel of 16 bits.
    private static void WriteWave(string path, double seconds, Func<double, double>? level = null)
    {
        int count = (int)(Rate * seconds);
        using var writer = new BinaryWriter(File.Create(path), Encoding.ASCII);
        writer.Write("RIFF"u8);
        writer.Write(36 + (count * sizeof(short)));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(Rate);
        writer.Write(Rate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(count * sizeof(short));
        for (int i = 0; i < count; i++)
        {
            double at = (double)i / Rate;
            writer.Write((short)(short.MaxValue * (level?.Invoke(at) ?? Math.Sin(Math.Tau * 440 * at))));
        }
    }

    private sealed class Tab : IDisposable
    {
        private Tab(EditViewModel editor)
        {
            Editor = editor;
            Browser = new FileBrowserTabViewModel(editor);
            View = new FileBrowserTabView { DataContext = Browser };
            Window = new Window { Content = View, Width = 400, Height = 500 };
            ToolTip.SetServiceEnabled(Window, false);
            Window.Show();
            HeadlessTestHelpers.Render(3);
        }

        public EditViewModel Editor { get; }

        public FileBrowserTabViewModel Browser { get; }

        public FileBrowserTabView View { get; }

        public Window Window { get; }

        public string Root => TestShell.ProjectRoot(Editor);

        public static async Task<Tab> OpenAsync(string name, Action<string> prepare)
        {
            EditViewModel editor = (await TestShell.OpenNewSceneAsync(name)).Editor;
            prepare(TestShell.ProjectRoot(editor));
            var tab = new Tab(editor);
            await HeadlessTestHelpers.WaitUntilAsync(() => tab.Browser.Groups.Value.Count > 0 && !tab.Browser.IsLoadingMediaFiles.Value);
            HeadlessTestHelpers.Render(3);
            return tab;
        }

        public FileSystemItemViewModel Item(string name) => Browser.MediaFileItems.Single(item => item.FileName == name);

        public FileEntryControl Entry(string name)
            => View.GetVisualDescendants().OfType<FileEntryControl>().Single(entry => entry.Item?.FileName == name && entry.IsEffectivelyVisible);

        public Point At(Control control, double position)
            => control.TranslatePoint(new Point(control.Bounds.Width * position, control.Bounds.Height / 2), Window)!.Value;

        public void Move(Control control, double position)
        {
            Window.MouseMove(At(control, position));
            HeadlessTestHelpers.Render(3);
        }

        public void Hover(Control control) => Move(control, 0.5);

        public void Click(Control control)
        {
            Point point = At(control, 0.5);
            Window.MouseMove(point);
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            HeadlessTestHelpers.Render(3);
        }

        public void Press(Key key, Control control)
        {
            control.Focus(NavigationMethod.Tab);
            Window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
            Window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
            HeadlessTestHelpers.Render(3);
        }

        public void Dispose()
        {
            Window.Close();
            HeadlessTestHelpers.Settle();
            Browser.Dispose();
        }
    }

    private sealed class FakePlayer : ISoundFilePlayer
    {
        public List<Playback> Playbacks { get; } = [];

        public ISoundFilePlayback Play(string path)
        {
            _ = StopAsync();
            var playback = new Playback(path);
            Playbacks.Add(playback);
            return playback;
        }

        public Task StopAsync(Func<string, bool>? isMeant = null)
            => Playbacks.LastOrDefault() is { } last && isMeant?.Invoke(last.Path) != false ? last.DisposeAsync().AsTask() : Task.CompletedTask;
    }

    // Has the file open as a decoder does, which keeps Windows from moving or deleting it.
    private sealed class Playback(string path) : ISoundFilePlayback
    {
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly FileStream _file = File.OpenRead(path);

        public string Path => path;

        public double Progress { get; set; }

        public Task Completion => _end.Task;

        public bool IsClosed { get; private set; }

        public void End() => _end.SetResult();

        public void LetGo() => _file.Dispose();

        public ValueTask DisposeAsync()
        {
            _file.Dispose();
            IsClosed = true;
            _end.TrySetResult();
            return default;
        }
    }

    // Videos that say which of their pictures were read.
    private sealed class NumberedDecoder : IDecoderInfo
    {
        public const string Extension = ".numbered";
        public const int Frames = 300;
        private int _open;
        private int _opened;

        public ConcurrentQueue<int> Read { get; } = [];

        public int OpenReaders => Volatile.Read(ref _open);

        public int Opened => Volatile.Read(ref _opened);

        public string Name => "Numbered";

        public MediaReader? Open(string file, MediaOptions options)
        {
            if (!file.EndsWith(Extension, StringComparison.Ordinal)) return null;

            Interlocked.Increment(ref _open);
            Interlocked.Increment(ref _opened);
            return new Reader(this);
        }

        public IEnumerable<string> VideoExtensions() => [Extension];

        public IEnumerable<string> AudioExtensions() => [];

        private sealed class Reader(NumberedDecoder owner) : MediaReader
        {
            public override VideoStreamInfo VideoInfo { get; } = new("test", Frames, new Beutl.Media.PixelSize(160, 90), new Rational(30));

            public override AudioStreamInfo AudioInfo => throw new NotSupportedException();

            public override bool HasVideo => true;

            public override bool HasAudio => false;

            public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
            {
                owner.Read.Enqueue(frame);
                var bitmap = new Bitmap(160, 90);
                bitmap.SKBitmap.Erase(new SkiaSharp.SKColor((byte)(255 * frame / (Frames - 1)), 0, 0));
                image = Ref<Bitmap>.Create(bitmap);
                return true;
            }

            public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
            {
                sound = null;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) Interlocked.Decrement(ref owner._open);
            }
        }
    }

    // A device that plays what it has as far as the test says.
    private sealed class Sink : IAudioSink
    {
        private readonly object _gate = new();
        private readonly Queue<long> _ends = new();
        private readonly List<float> _left = [];
        private readonly List<float> _right = [];
        private long _until;
        private bool _hasStarted;

        public float[] Left { get { lock (_gate) return [.. _left]; } }

        public float[] Right { get { lock (_gate) return [.. _right]; } }

        public HashSet<int> Rates { get; } = [];

        public bool HasStopped { get; private set; }

        public int BufferCount => 2;

        public long PlayedSamples { get { lock (_gate) return _hasStarted ? Math.Min(_until, _left.Count) : 0; } }

        public int ProcessedBufferCount { get { lock (_gate) return _ends.Count(end => end <= PlayedSamples); } }

        public bool IsPlaying { get { lock (_gate) return _hasStarted && !HasStopped && PlayedSamples < _left.Count; } }

        public void QueueBuffer(AudioBuffer? audio)
        {
            lock (_gate)
            {
                Rates.Add(audio!.SampleRate);
                _left.AddRange(audio.GetChannelData(0));
                _right.AddRange(audio.GetChannelData(1));
                _ends.Enqueue(_left.Count);
            }
        }

        public void RequeueProcessedBuffer(AudioBuffer? audio)
        {
            lock (_gate) _ends.Dequeue();
            QueueBuffer(audio);
        }

        public void ReleaseProcessedBuffers()
        {
            lock (_gate)
            {
                while (_ends.TryPeek(out long end) && end <= PlayedSamples) _ends.Dequeue();
            }
        }

        public void PlayTo(long sample)
        {
            lock (_gate) _until = sample;
        }

        public void Play()
        {
            lock (_gate) _hasStarted = true;
        }

        public void Stop() => HasStopped = true;
    }
}
