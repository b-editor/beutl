using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The still that the menu of a video puts in at the playhead, and the card that tells of it.
[TestFixture, NonParallelizable]
public sealed class FreezeFrameTests
{
    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_still_is_put_in_and_the_card_changes_how_long_it_is()
    {
        using Shown shown = await Shown.OpenAsync();
        IProperty<int> last = TestShell.Configuration.EditorConfig.LastFreezeFrameSeconds;
        last.Value = 2;
        int steps = shown.History.UndoCount;
        Assert.That(shown.OpenMenu(shown.Sound), Is.Null);
        Assert.That(shown.OpenMenu(shown.Video)!.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text), Is.EqualTo(new[] { "ここに挿入", "ここから最後まで" }));

        shown.Timeline.InsertFreezeFrame(shown.Video);
        await shown.SettleAsync();
        await shown.CaptureAsync("inserted");

        TabStrip lengths = shown.Card<TabStrip>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(shown.Timeline.Notice.Value!.Text, Is.EqualTo("フリーズフレーム"));
            Assert.That(shown.Card<TabStripItem>().Select(item => item.Content), Is.EqualTo(new[] { "1秒", "2秒", "3秒", "5秒" }));
            Assert.That(lengths.SelectedIndex, Is.EqualTo(1));
            Assert.That(shown.Stills.Select(still => still.Length.Value.ToSeconds()), Is.EqualTo(new[] { 2.0, 2.0 }));
            Assert.That(shown.Selected, Is.EqualTo(shown.Stills.Take(1)));
            Assert.That(shown.Marked, Is.EquivalentTo(shown.Stills));
            Assert.That(shown.Later.Start.Value.ToSeconds(), Is.EqualTo(11));
        });

        // The other length takes the place of the first in one step, and the card stays for the next one.
        foreach ((int index, double seconds) in new[] { (3, 5.0), (0, 1.0) })
        {
            HeadlessTestHelpers.Click(shown.Card<TabStripItem>().ElementAt(index), move: true);
            await shown.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(shown.Stills.Select(still => still.Length.Value.ToSeconds()), Is.EqualTo(new[] { seconds, seconds }));
                Assert.That(shown.Later.Start.Value.ToSeconds(), Is.EqualTo(9 + seconds));
                Assert.That((shown.History.UndoCount, last.Value), Is.EqualTo((steps + 1, (int)seconds)));
                Assert.That((shown.Timeline.Notice.Value?.Choice?.Selected, lengths.SelectedIndex), Is.EqualTo((index, index)));
                Assert.That(shown.Selected, Is.EqualTo(shown.Stills.Take(1)));
                Assert.That(lengths.IsKeyboardFocusWithin, Is.False);
            });
        }

        shown.Timeline.Notice.Value!.Actions.Single(action => action.Text == "元に戻す").Run();
        await shown.SettleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(shown.Timeline.Notice.Value, Is.Null);
            Assert.That(shown.Scene.Children, Has.Count.EqualTo(5));
            Assert.That(shown.Video.Length.Value.ToSeconds(), Is.EqualTo(9));
        });
    }

    [AvaloniaTest]
    public async Task Another_length_leaves_a_nudge_alone_that_was_not_saved_yet()
    {
        using Shown shown = await Shown.OpenAsync();
        TestShell.Configuration.EditorConfig.LastFreezeFrameSeconds.Value = 2;
        // The still goes before the later video, with room on its left.
        shown.Video.Length.Value = shown.Sound.Length.Value = MediaTime.FromSeconds(7);
        shown.History.Commit("Setup");
        shown.Timeline.Seek(MediaTime.FromSeconds(9));
        shown.Timeline.InsertFreezeFrame(shown.Later);
        await shown.SettleAsync();
        int steps = shown.History.UndoCount;
        Element still = shown.Stills.Single();

        shown.Timeline.NudgeSelectedElements(-1, TimelineTabViewModel.NudgeUnit.Frame);
        MediaTime nudged = still.Start.Value;
        Assert.That((nudged.ToSeconds() < 9, shown.History.UndoCount), Is.EqualTo((true, steps)), "It waits.");
        shown.Timeline.Notice.Value!.Choice!.Choose(3);

        Assert.That((still.Start.Value, still.Length.Value.ToSeconds(), shown.History.UndoCount), Is.EqualTo((nudged, 2.0, steps + 1)));
        Assert.That(shown.Timeline.Notice.Value, Is.Null);
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task To_the_end_only_the_picture_stops_and_nothing_is_put_in_before_what_is_locked()
    {
        using Shown shown = await Shown.OpenAsync();
        shown.Later.IsLocked.Value = true;
        shown.History.Commit("Lock");

        shown.Timeline.InsertFreezeFrame(shown.Video);
        await shown.SettleAsync();
        shown.Capture("locked");
        Assert.That((shown.Timeline.Notice.Value!.Text, shown.Timeline.Notice.Value.IsCaution), Is.EqualTo(("ロックした要素があるため、挿入できません", true)));
        Assert.That(shown.Card<TabStrip>().Single().IsVisible, Is.False);

        shown.Timeline.FreezeToEnd(shown.Video);
        await shown.SettleAsync();
        await shown.CaptureAsync("to-end");
        Assert.Multiple(() =>
        {
            Assert.That(shown.Timeline.Notice.Value!.Text, Is.EqualTo("最後まで止めました"));
            Assert.That(shown.Marked.Single().Range, Is.EqualTo(TimeRange.FromSeconds(4, 5)));
            Assert.That(shown.Sound.Length.Value.ToSeconds(), Is.EqualTo(9));
            // It stands still already.
            Assert.That(shown.OpenMenu(shown.Marked.Single()), Is.Null);
        });
    }

    // A video of 9 s with its sound, and another one after it. The playhead is at 4 s, where a title is shown too.
    private sealed class Shown : IDisposable
    {
        private readonly DarkBorderTheme _theme = new();

        public required EditViewModel Editor { get; init; }

        public required Window Window { get; init; }

        public Scene Scene => Editor.Scene;

        public Element Video { get; private set; } = null!;

        public Element Sound { get; private set; } = null!;

        public Element Later { get; private set; } = null!;

        public TimelineTabViewModel Timeline => Editor.FindToolTab<TimelineTabViewModel>()!;

        public HistoryManager History => Editor.HistoryManager;

        public IEnumerable<Element> Stills => Scene.Children.Where(FreezeFrameService.StandsStill).OrderBy(element => element.ZIndex.Value);

        public IEnumerable<Element> Selected => Editor.GetRequiredService<IEditorSelection>().SelectedElements;

        // Those with the mark of a still before their name.
        public IEnumerable<Element> Marked
            => Window.GetVisualDescendants().OfType<ElementView>()
                .Where(view => view.GetVisualDescendants().Single(visual => visual.Name == "standsStillIcon").IsVisible)
                .Select(view => ((ElementViewModel)view.DataContext!).Model);

        public static async Task<Shown> OpenAsync()
        {
            TestShell.EnsureDecoder<WaveDecoderInfo>();
            TestShell.EnsureDecoder<ClipDecoder>();
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("freeze-frame", 960, 540, duration: MediaTime.FromSeconds(16));
            string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
            var window = new Window { Content = new EditView { DataContext = editor }, Width = 1500, Height = 900 };
            window.Show();
            HeadlessTestHelpers.Render(4);
            var shown = new Shown { Editor = editor, Window = window };
            string voice = Path.Combine(directory, "voice.wav"), music = Path.Combine(directory, "music.wav");
            WriteWave(voice, 16, static at => 0.6 * Math.Pow(Math.Abs(Math.Sin(Math.PI * at * 1.7)), 5) * Math.Sin(2 * Math.PI * 330 * at));
            WriteWave(music, 16, static at => 0.4 * Math.Exp(-(at % 0.6) * 7) * Math.Sin(2 * Math.PI * 220 * at));
            shown.Video = Add("店内", CreateVideo("店内"), 0, 9, 0);
            shown.Sound = Add("店内", new SourceSound { Source = { Value = SoundSource.Open(voice) } }, 0, 9, 1);
            shown.Later = Add("窓辺", CreateVideo("窓辺"), 9, 5, 0);
            Add("挽きたての豆で", new TextBlock { Text = { Value = "挽きたての豆で" }, Size = { Value = 48 } }, 2.6, 3.8, 2);
            Add("BGM", new SourceSound { Source = { Value = SoundSource.Open(music) } }, 0, 14, 3);
            scene.Groups.Add([shown.Video.Id.Value, shown.Sound.Id.Value]);
            editor.HistoryManager.Commit("Setup");
            shown.Timeline.Seek(MediaTime.FromSeconds(4));
            await shown.SettleAsync();
            shown.Timeline.FitAll.Execute();
            await shown.SettleAsync();
            return shown;

            SourceVideo CreateVideo(string name)
            {
                string path = Path.Combine(directory, name + ".frz");
                File.WriteAllText(path, name);
                var source = new VideoSource();
                source.ReadFrom(new Uri(path));
                return new SourceVideo { Source = { Value = source }, FrameFit = { Value = FrameFit.Fit } };
            }

            Element Add(string name, EngineObject content, double start, double length, int layer)
            {
                Element element = ElementDescriptionMaterializer.CreateElement(
                    content, name, MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), layer, position: null);
                element.Uri = ElementFileNaming.GetUri(scene.Uri!, element.Id.Value);
                scene.Children.Add(element);
                return element;
            }
        }

        public IEnumerable<T> Card<T>() where T : Control
            => Window.GetVisualDescendants().OfType<TimelineNoticeCard>().Single().GetVisualDescendants().OfType<T>();

        // The item with the still in the menu of an element, or null where it has none.
        public FAMenuFlyoutSubItem? OpenMenu(Element element)
        {
            Border target = Window.GetVisualDescendants().OfType<ElementView>()
                .Single(view => (view.DataContext as ElementViewModel)?.Model == element).FindControl<Border>("border")!;
            var menu = (FAMenuFlyout)target.ContextFlyout!;
            HeadlessTestHelpers.Click(target, null, MouseButton.Right, move: true, ticks: 5);
            FAMenuFlyoutSubItem? item = menu.Items.OfType<FAMenuFlyoutSubItem>().SingleOrDefault(item => item.Text == Strings.FreezeFrame);
            if (item is not null) HeadlessCapture.SaveIfRequested(menu.Popup.Child!, nameof(FreezeFrameTests), "menu");
            menu.Hide();
            HeadlessTestHelpers.Render(4);
            return item;
        }

        public async Task SettleAsync()
        {
            for (int i = 0; i < 10; i++)
            {
                HeadlessTestHelpers.Render();
                await Task.Delay(10);
            }
        }

        public void Capture(string name)
        {
            HeadlessTestHelpers.Render(4);
            HeadlessCapture.SaveIfRequested(Window, nameof(FreezeFrameTests), name);
        }

        // With the pictures and waveforms of now, which wait for a while without edits.
        public async Task CaptureAsync(string name)
        {
            if (!HeadlessCapture.IsRequested) return;

            await Task.Delay(1500);
            await SettleAsync();
            Capture(name);
        }

        public void Dispose()
        {
            Window.Close();
            _theme.Dispose();
        }

        private static void WriteWave(string path, int seconds, Func<double, double> level)
        {
            const int Rate = 48000;
            using var writer = new BinaryWriter(File.Create(path));
            writer.Write("RIFF"u8);
            writer.Write(36 + (seconds * Rate * 2));
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(Rate);
            writer.Write(Rate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(seconds * Rate * 2);
            for (int i = 0; i < seconds * Rate; i++)
                writer.Write((short)(short.MaxValue * level((double)i / Rate)));
        }
    }

    // 20 s of a colour that changes with the time.
    private sealed class ClipDecoder : IDecoderInfo
    {
        public string Name => "Freeze frame clips";

        public IEnumerable<string> VideoExtensions() => [".frz"];

        public IEnumerable<string> AudioExtensions() => [];

        public MediaReader? Open(string file, MediaOptions options)
            => Path.GetExtension(file) == ".frz" && options.StreamsToLoad.HasFlag(MediaMode.Video) ? new Reader() : null;

        private sealed class Reader : MediaReader
        {
            public override VideoStreamInfo VideoInfo => new("clip", 600, new PixelSize(320, 180), new Rational(30, 1));

            public override AudioStreamInfo AudioInfo => throw new InvalidOperationException();

            public override bool HasVideo => true;

            public override bool HasAudio => false;

            public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
            {
                var bitmap = new Bitmap(320, 180);
                bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888((byte)(60 + (frame % 150)), 90, (byte)(200 - (frame % 150)), 255));
                image = Ref<Bitmap>.Create(bitmap);
                return true;
            }

            public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
            {
                sound = null;
                return false;
            }
        }
    }
}
