using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor;
using Beutl.Editor.Components.Clipping;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// The marks where the sound of a scene is over 0 dB.
[NonParallelizable]
[TestFixture]
public class ClippingMarksTests
{
    [AvaloniaTest]
    public async Task A_sound_that_is_too_loud_is_marked_and_its_link_lowers_it_in_one_step()
    {
        using Shown shown = await Shown.OpenAsync();
        Element voice = shown.AddSound("ナレーション", "voice.wav", start: 1, layer: 1, gain: 170);
        var sound = (SourceSound)voice.Objects[0];
        shown.Commit();
        await shown.SettleAsync();

        ClippingRange range = shown.Monitor.GetRanges(sound).Single();
        Assert.Multiple(() =>
        {
            // The loud part of the file is from its third second on, for half a second.
            Assert.That(range.Start.ToSeconds(), Is.EqualTo(3).Within(0.05));
            Assert.That(range.End.ToSeconds(), Is.EqualTo(3.5).Within(0.05));
            Assert.That(range.PeakDb, Is.EqualTo(20 * Math.Log10(0.8 * 1.7)).Within(0.1));
            Assert.That(shown.Monitor.Mix.Single().Start.ToSeconds(), Is.EqualTo(4).Within(0.05), "in times of the scene");
            Assert.That(shown.Monitor.Mix.Single().PeakDb, Is.EqualTo(range.PeakDb).Within(0.01), "before the limiter of the mix");
            Assert.That(shown.Ruler.Clippings, Is.EqualTo(shown.Monitor.Mix));
            Assert.That(shown.Marks(voice).Ranges, Is.EqualTo(shown.Monitor.GetRanges(sound)));
        });

        shown.Editor.GetRequiredService<IEditorSelection>().Select(voice);
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return shown.Window.GetVisualDescendants().OfType<SoundClippingRow>().Any(row => row.IsEffectivelyVisible);
        });
        shown.Capture("too-loud");
        SoundClippingRow row = shown.Window.GetVisualDescendants().OfType<SoundClippingRow>().Single();
        Button link = row.GetVisualDescendants().OfType<Button>().Single();
        HeadlessTestHelpers.Click(link, move: true);
        // A second click would lower it again by what was measured before.
        Assert.That(link.IsEffectivelyVisible, Is.False);
        // The highest sample is 1 dB below full scale then.
        Assert.That(sound.Gain.Value, Is.EqualTo(MathF.Floor((float)(Math.Pow(10, -1 / 20d) / 0.8 * 100))).Within(1));
        await shown.SettleAsync();

        Assert.That(shown.Monitor.Mix, Is.Empty);
        Assert.That(shown.Marks(voice).Ranges, Is.Empty);
        Assert.That(shown.Window.GetVisualDescendants().OfType<SoundClippingRow>(), Is.Empty);
        shown.Capture("lowered");

        shown.Editor.HistoryManager.Undo();
        Assert.That(sound.Gain.Value, Is.EqualTo(170));
        await shown.SettleAsync();
        Assert.That(shown.Monitor.Mix, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Two_sounds_that_are_too_loud_together_are_marked_on_the_ruler_alone()
    {
        using Shown shown = await Shown.OpenAsync();
        Element voice = shown.AddSound("ナレーション", "voice.wav", start: 1, layer: 1, gain: 100);
        Element music = shown.AddSound("BGM", "music.wav", start: 0, layer: 2, gain: 100);
        shown.Commit();
        await shown.SettleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(shown.Monitor.Mix.Single().Start.ToSeconds(), Is.EqualTo(4).Within(0.05));
            Assert.That(shown.Marks(voice).Ranges.Concat(shown.Marks(music).Ranges), Is.Empty);
        });
        shown.HoverRuler(4.25);
        shown.Capture("together");
        Assert.That(ToolTip.GetTip(shown.Ruler), Is.Not.Null);

        // What is not heard is not too loud.
        shown.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsAudioMuted = { Value = true } });
        await shown.SettleAsync();
        Assert.That(shown.Monitor.Mix, Is.Empty);
    }

    [AvaloniaTest]
    public async Task The_settings_say_how_far_over_0_dB_a_mark_starts()
    {
        using Shown shown = await Shown.OpenAsync();
        // 0.8 at 130% is over 0 dB by 0.34 dB.
        Element voice = shown.AddSound("ナレーション", "voice.wav", start: 1, layer: 1, gain: 130);
        shown.Commit();
        await shown.SettleAsync();
        Assert.That(shown.Monitor.Mix, Is.Empty, "1 dB at first");

        IProperty<float> threshold = TestShell.Configuration.EditorConfig.ClippingMarkThreshold;
        try
        {
            threshold.Value = 0;
            await shown.SettleAsync();
            Assert.That(shown.Marks(voice).Ranges.Single().PeakDb, Is.EqualTo(0.34).Within(0.02));
            Assert.That(shown.Monitor.Mix, Has.Count.EqualTo(1));
        }
        finally
        {
            threshold.Value = 1;
        }
    }

    [AvaloniaTest]
    public async Task An_edit_measures_only_the_seconds_that_it_can_change()
    {
        using Shown shown = await Shown.OpenAsync();
        Element voice = shown.AddSound("ナレーション", "voice.wav", start: 1, layer: 1, gain: 170);
        Element title = shown.AddElement("題名", start: 0, length: 12, layer: 0, new RectShape());
        Element last = shown.AddSound("効果音", "music.wav", start: 10, layer: 3, gain: 100, length: 1);
        shown.Commit();
        await shown.SettleAsync();
        ClippingRange before = shown.Monitor.GetRanges((Sound)voice.Objects[0]).Single();
        int measured = shown.Monitor.MeasuredSeconds;
        Assert.That(measured, Is.GreaterThanOrEqualTo(12));

        ((RectShape)title.Objects[0]).Width.Value = 50;
        await shown.SettleAsync();
        Assert.That(shown.Monitor.MeasuredSeconds, Is.EqualTo(measured), "a picture has no sound");

        ((Sound)last.Objects[0]).Gain.Value = 250;
        await shown.SettleAsync();
        Assert.Multiple(() =>
        {
            // The second of the sound, the one after it, and two to lead in.
            Assert.That(shown.Monitor.MeasuredSeconds - measured, Is.EqualTo(4));
            Assert.That(shown.Monitor.GetRanges((Sound)last.Objects[0]), Is.Not.Empty);
            Assert.That(shown.Monitor.GetRanges((Sound)voice.Objects[0]).Single(), Is.EqualTo(before));
        });

        voice.Start.Value = MediaTime.FromSeconds(2);
        await shown.SettleAsync();
        Assert.That(shown.Monitor.GetRanges((Sound)voice.Objects[0]).Single().Start.ToSeconds(), Is.EqualTo(3).Within(0.05), "it moves with the sound");
        Assert.That(shown.Monitor.Mix[0].Start.ToSeconds(), Is.EqualTo(5).Within(0.05));
    }

    [AvaloniaTest]
    public async Task Keyframes_are_lowered_together_and_a_limiter_leaves_nothing_to_mark()
    {
        using Shown shown = await Shown.OpenAsync();
        Element voice = shown.AddSound("ナレーション", "voice.wav", start: 0, layer: 1, gain: 100);
        var sound = (SourceSound)voice.Objects[0];
        var volume = new KeyFrameAnimation<float>();
        volume.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100 } }, out _);
        volume.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(3) }, Value = { Value = 200 } }, out _);
        sound.Gain.SetKeyFrameAnimation(volume);
        shown.Commit();
        await shown.SettleAsync();
        Assert.That(shown.Monitor.GetRanges(sound), Is.Not.Empty);

        using (var row = new SoundClippingViewModel(sound, shown.Editor))
        {
            row.Lower();
        }

        float[] values = [.. volume.KeyFrames.OfType<KeyFrame<float>>().Select(frame => frame.Value.Value)];
        Assert.That(values[1] / values[0], Is.EqualTo(2).Within(0.001));
        await shown.SettleAsync();
        Assert.That(shown.Monitor.GetRanges(sound), Is.Empty);

        sound.Gain.SetKeyFrameAnimation(null);
        sound.Gain.Value = 300;
        await shown.SettleAsync();
        Assert.That(shown.Monitor.GetRanges(sound), Is.Not.Empty);
        sound.Effect.Value = new LimiterEffect();
        await shown.SettleAsync();
        Assert.That(shown.Monitor.GetRanges(sound), Is.Empty);
    }

    private sealed class Shown : IDisposable
    {
        private readonly string _directory;

        private Shown(Scene scene, EditViewModel editor, Window window, string directory)
        {
            Scene = scene;
            Editor = editor;
            Window = window;
            _directory = directory;
        }

        public Scene Scene { get; }

        public EditViewModel Editor { get; }

        public Window Window { get; }

        public ClippingMonitor Monitor => Editor.GetRequiredService<ClippingMonitor>();

        public TimelineScale Ruler => Window.GetVisualDescendants().OfType<TimelineTabView>().Single()
            .GetVisualDescendants().OfType<TimelineScale>().First();

        public static async Task<Shown> OpenAsync()
        {
            TestShell.EnsureDecoder<WaveDecoderInfo>();
            await TestReset.ResetShellAsync();
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("clipping", 640, 360, duration: MediaTime.FromSeconds(12));
            string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
            WriteWave(Path.Combine(directory, "voice.wav"), at => at is >= 3 and < 3.5 ? 0.8 : 0.4 * Math.Abs(Math.Sin(at * 5)));
            WriteWave(Path.Combine(directory, "music.wav"), _ => 0.5);
            var window = new Window
            {
                Content = new EditView { DataContext = editor },
                Width = 1512,
                Height = 945,
                RequestedThemeVariant = ThemeVariant.Dark,
            };
            window.Show();
            var shown = new Shown(scene, editor, window, directory);
            TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()!;
            timeline.Options.Value = timeline.Options.Value with { Scale = 0.6f };
            return shown;
        }

        public Element AddSound(string name, string file, double start, int layer, float gain, double length = 10)
            => AddElement(name, start, length, layer, new SourceSound
            {
                Source = { Value = SoundSource.Open(Path.Combine(_directory, file)) },
                Gain = { Value = gain },
            });

        public Element AddElement(string name, double start, double length, int layer, EngineObject content)
        {
            var element = new Element
            {
                Name = { Value = name },
                Start = { Value = MediaTime.FromSeconds(start) },
                Length = { Value = MediaTime.FromSeconds(length) },
                ZIndex = { Value = layer },
                AccentColor = { Value = Beutl.Media.Color.Parse("#C8D86A") },
                Uri = new Uri(Path.Combine(_directory, $"{Guid.NewGuid():N}.belm")),
            };
            element.AddObject(content);
            Scene.Children.Add(element);
            return element;
        }

        public void Commit() => Editor.HistoryManager.Commit("Set up");

        // The edit starts the measuring after a moment, so it is seen to begin before it is seen to end.
        public Task SettleAsync() => HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Monitor.IsSettled;
        });

        public ClippingMarks Marks(Element element) => Window.GetVisualDescendants().OfType<ElementView>()
            .Single(view => view.DataContext is ElementViewModel shown && shown.Model == element)
            .GetVisualDescendants().OfType<ClippingMarks>().Single();

        public void HoverRuler(double seconds)
        {
            TimelineTabViewModel timeline = Editor.FindToolTab<TimelineTabViewModel>()!;
            Window.MouseMove(Ruler.TranslatePoint(
                new Avalonia.Point(ToPixels(seconds, timeline.Options.Value.Scale), Ruler.Bounds.Height - 2), Window)!.Value);
            HeadlessTestHelpers.Render();
        }

        public void Capture(string name)
        {
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(Window, nameof(ClippingMarksTests), name);
        }

        public void Dispose() => Window.Close();

        private static double ToPixels(double seconds, float scale)
            => MediaTime.FromSeconds(seconds).TimeToPixel(scale);

        // A tone of 440 Hz in stereo at 48 kHz for 10 seconds.
        private static void WriteWave(string path, Func<double, double> level)
        {
            const int rate = 48000, seconds = 10, bytes = rate * seconds * 2 * sizeof(short);
            using var writer = new BinaryWriter(File.Create(path));
            writer.Write("RIFF"u8);
            writer.Write(36 + bytes);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)2);
            writer.Write(rate);
            writer.Write(rate * 4);
            writer.Write((short)4);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(bytes);
            for (int i = 0; i < rate * seconds; i++)
            {
                double at = i / (double)rate;
                short sample = (short)(short.MaxValue * level(at) * Math.Sin(2 * Math.PI * 440 * at));
                writer.Write(sample);
                writer.Write(sample);
            }
        }
    }
}
