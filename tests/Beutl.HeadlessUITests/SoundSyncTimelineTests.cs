using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// Putting a separate recording to the picture by its sound, from the bar of the selection.
[TestFixture, NonParallelizable]
public sealed class SoundSyncTimelineTests
{
    private const int Rate = 16000;

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_bar_syncs_a_recording_and_offers_to_mute_the_camera()
    {
        using var theme = new DarkBorderTheme();
        TestShell.EnsureDecoder<WaveDecoderInfo>();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("sound-sync", duration: MediaTime.FromSeconds(16));
        string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        float[] room = CreateNoise(14);
        Write(Path.Combine(directory, "camera.wav"), room.AsSpan(3 * Rate, 8 * Rate));
        Write(Path.Combine(directory, "recorder.wav"), room);
        Write(Path.Combine(directory, "music.wav"), CreateNoise(6, seed: 5));
        var window = new Window { Content = new EditView { DataContext = editor }, Width = 1500, Height = 900 };
        window.Show();
        HeadlessTestHelpers.Render(4);
        try
        {
            Uri camera = new(Path.Combine(directory, "camera.wav"));
            var video = new VideoSource();
            video.ReadFrom(camera);
            Element picture = Add("カメラ", new SourceVideo { Source = { Value = video } }, start: 4, length: 8, layer: 0);
            Element sound = Add("カメラ", CreateSound("camera.wav"), start: 4, length: 8, layer: 1);
            Element voice = Add("レコーダー", CreateSound("recorder.wav"), start: 2, length: 13, layer: 2);
            Element music = Add("BGM", CreateSound("music.wav"), start: 0, length: 6, layer: 3);
            editor.HistoryManager.Commit("Setup");
            var timeline = editor.FindToolTab<TimelineTabViewModel>()!;
            Select(picture, sound, voice);
            var bar = window.GetVisualDescendants().OfType<TimelineSelectionBar>().Single();
            var align = (FAMenuFlyout)bar.FindControl<Button>("alignButton")!.Flyout!;
            align.ShowAt(bar);
            HeadlessTestHelpers.Render(4);
            FAMenuFlyoutItem item = align.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == "音声の波形で同期");
            Assert.That(item.IsVisible, Is.True);
            HeadlessCapture.SaveIfRequested(align.Popup.Child!, nameof(SoundSyncTimelineTests), "menu");

            item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            align.Hide();
            TimelineNotice running = timeline.Notice.Value!;
            Assert.That((running.Text, running.CanClose, running.Actions.Single().Text), Is.EqualTo(("音声を解析中 0%", false, "キャンセル")));
            await SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That((timeline.Notice.Value?.Kind, timeline.Notice.Value?.Text), Is.EqualTo((TimelineNoticeKind.Done, "同期しました")));
                Assert.That(voice.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
                Assert.That(Label(voice), Is.EqualTo("\u22121.00秒"));
                Assert.That(Label(sound), Is.Null);
            });
            await CaptureAsync("synced");

            TimelineNoticeAction mute = timeline.Notice.Value!.Actions[^1];
            Assert.That(mute.Text, Is.EqualTo("カメラの音をミュート"));
            mute.Run();
            await SettleAsync();
            Assert.That((sound.IsEnabled.Value, voice.IsEnabled.Value, timeline.Notice.Value?.Text), Is.EqualTo((false, true, "カメラの音をミュートしました")));

            Select(voice, music);
            timeline.SyncSound();
            await SettleAsync();
            Assert.That((timeline.Notice.Value?.Kind, timeline.Notice.Value?.Text), Is.EqualTo((TimelineNoticeKind.Caution, "「BGM」に一致する音がありません")));
            await CaptureAsync("no-match");

            void Select(params Element[] elements)
            {
                timeline.ClearSelected();
                foreach (Element element in elements) timeline.SelectElement(timeline.GetViewModelFor(element)!);
                HeadlessTestHelpers.Render(4);
            }

            async Task SettleAsync()
            {
                await timeline.SyncingSound.WaitAsync(TestLimits.Hang);
                HeadlessTestHelpers.Render(4);
            }

            async Task CaptureAsync(string name)
            {
                if (!HeadlessCapture.IsRequested) return;

                timeline.FitAll.Execute();
                for (int i = 0; i < 30; i++)
                {
                    HeadlessTestHelpers.Render();
                    await Task.Delay(50);
                }

                HeadlessCapture.SaveIfRequested(window, nameof(SoundSyncTimelineTests), name);
            }
        }
        finally
        {
            window.Close();
        }

        Element Add(string name, Engine.EngineObject content, double start, double length, int layer)
        {
            Element element = ElementDescriptionMaterializer.CreateElement(
                content, name, MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), layer, position: null);
            element.Uri = ElementFileNaming.GetUri(scene.Uri!, element.Id.Value);
            scene.Children.Add(element);
            return element;
        }

        SourceSound CreateSound(string file) => new() { Source = { Value = SoundSource.Open(Path.Combine(directory, file)) } };

        string? Label(Element element)
        {
            var view = window.GetVisualDescendants().OfType<ElementView>().Single(view => (view.DataContext as ElementViewModel)?.Model == element);
            var label = (Border)view.GetVisualDescendants().Single(static visual => visual.Name == "noticeLabel");
            return label.IsEffectivelyVisible ? ((Avalonia.Controls.TextBlock)label.Child!).Text : null;
        }
    }

    // Noise that gets louder and quieter, never twice in the same way.
    private static float[] CreateNoise(double seconds, int seed = 1)
    {
        var random = new Random(seed);
        var samples = new float[(int)(seconds * Rate)];
        for (int at = 0; at < samples.Length;)
        {
            int length = random.Next(Rate / 12, Rate / 3);
            double level = 0.1 + (0.7 * random.NextDouble());
            for (int i = 0; i < length && at < samples.Length; i++, at++)
                samples[at] = (float)((random.NextDouble() - 0.5) * level * Math.Sin(Math.PI * i / length));
        }

        return samples;
    }

    private static void Write(string path, ReadOnlySpan<float> samples)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + (samples.Length * 2));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(Rate);
        writer.Write(Rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples.Length * 2);
        foreach (float sample in samples) writer.Write((short)(short.MaxValue * sample));
    }
}
