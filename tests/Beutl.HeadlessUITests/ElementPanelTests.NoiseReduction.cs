using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.NoiseReductionProperties.ViewModels;
using Beutl.Editor.Components.NoiseReductionProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Language;
using Beutl.Matting;
using Beutl.RuntimeComponents;
using Beutl.Speech.VoiceIsolation;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Core.RuntimeComponents;

namespace Beutl.HeadlessUITests;

// The rows of the noise reduction, and the one above them that tells how the download of its model stands.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_noise_reduction_shows_the_rows_of_the_sounds_that_it_keeps()
    {
        using var theme = new DarkBorderTheme();
        using Panel_ panel = await OpenNoiseReductionAsync(NoiseReductionKeep.VoiceOnly);
        NoiseReductionEffect effect = NoiseEffect(panel);
        await CaptureNoiseAsync(panel, "voice-only");
        string[] voices = ShownNoiseNames(panel);

        ChooseSounds(panel, NoiseReductionKeep.OtherSounds);
        await CaptureNoiseAsync(panel, "other-sounds");
        string[] others = ShownNoiseNames(panel);
        NoiseReductionKeep chosen = effect.Keep.Value;
        panel.History.Undo();
        HeadlessTestHelpers.Render(4);

        Assert.Multiple(() =>
        {
            Assert.That(voices, Is.EqualTo(new[] { "残す音", "低減量 (dB)" }));
            Assert.That(others, Is.EqualTo(new[] { "残す音", "低減量 (dB)", "感度 (dB)", "スムージング (%)", "適応時間 (秒)" }));
            Assert.That(chosen, Is.EqualTo(NoiseReductionKeep.OtherSounds));
            Assert.That(effect.Keep.Value, Is.EqualTo(NoiseReductionKeep.VoiceOnly), "One step takes it back.");
            Assert.That(ShownNoiseNames(panel), Is.EqualTo(voices));
            Assert.That((effect.VoiceReduction.Value, effect.Reduction.Value), Is.EqualTo((24f, 12f)));
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_model_of_the_voices_is_shown_as_it_is_downloaded_and_can_be_stopped()
    {
        using var theme = new DarkBorderTheme();
        using var host = new VoiceModelHost();
        using Panel_ panel = await OpenNoiseReductionAsync(NoiseReductionKeep.VoiceOnly);
        EffectStatus loading = await NoiseStatusAsync(panel, status => status.Detail?.StartsWith('4') == true);
        await CaptureNoiseAsync(panel, "downloading");

        ClickNoise(panel, "stopButton");
        EffectStatus stopped = await NoiseStatusAsync(panel, status => status.Mark == EffectStatusMark.Stopped);
        await CaptureNoiseAsync(panel, "stopped");
        // Nothing but the user's asking lets it go on.
        host.Service.Start();
        HeadlessTestHelpers.Render(4);
        ModelState left = host.Service.GetModelStatus().State;
        ClickNoise(panel, "linkButton");
        EffectStatus again = await NoiseStatusAsync(panel, status => status.Progress is not null);

        Assert.Multiple(() =>
        {
            Assert.That(loading.Text, Is.EqualTo("モデルをダウンロード中"));
            Assert.That(loading.Detail, Is.EqualTo("4 / 10 MB"));
            Assert.That(loading.StopTip, Is.EqualTo("ダウンロードを停止"));
            Assert.That(stopped.Text, Is.EqualTo("ダウンロードを停止中"));
            Assert.That(stopped.Link, Is.EqualTo("再開"));
            Assert.That(left, Is.EqualTo(ModelState.Missing));
            Assert.That(again.Text, Is.EqualTo(loading.Text));
        });
    }

    // Something else is the removal of a background, or the user in the settings.
    [AvaloniaTest]
    [TestCase(false, ModelState.Missing)]
    [TestCase(true, ModelState.Downloading)]
    public async Task Stopping_the_download_of_the_voices_stops_the_runtime_unless_something_else_needs_it(bool isForOthers, ModelState expected)
    {
        using var host = new VoiceModelHost(isRuntimeInstalled: false);
        // The model is much smaller than the runtime, and so is there first.
        host.Arrive();
        if (isForOthers)
            host.Runtime.Start();
        // The preview asks again and again.
        host.Service.Start();
        host.Service.Start();
        ModelState before = host.Service.GetModelStatus().State;
        host.Service.StopDownload();
        if (!isForOthers)
            await HeadlessTestHelpers.WaitUntilAsync(() => !host.Runtime.IsRunning);

        Assert.That((before, host.Service.GetModelStatus().State), Is.EqualTo((ModelState.Downloading, expected)));
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_download_of_the_voices_that_fails_can_be_tried_again()
    {
        using var theme = new DarkBorderTheme();
        using var host = new VoiceModelHost { IsBroken = true };
        using Panel_ panel = await OpenNoiseReductionAsync(NoiseReductionKeep.VoiceOnly);
        EffectStatus failed = await NoiseStatusAsync(panel, status => status.Mark == EffectStatusMark.Failed);
        await CaptureNoiseAsync(panel, "download-failed");

        host.IsBroken = false;
        ClickNoise(panel, "linkButton");
        await NoiseStatusAsync(panel, status => status.Progress is not null);
        ChooseSounds(panel, NoiseReductionKeep.OtherSounds);

        Assert.Multiple(() =>
        {
            Assert.That(failed.Text, Is.EqualTo("モデルをダウンロードできません"));
            Assert.That(failed.Link, Is.EqualTo("再試行"));
            Assert.That(failed.ToolTip, Is.Not.Empty);
            Assert.That(NoiseModel(panel).Status.Value, Is.Null, "The other sounds need no model.");
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_computer_that_cannot_isolate_voices_says_so()
    {
        using var theme = new DarkBorderTheme();
        using var host = new VoiceModelHost(hasRuntime: false);
        using Panel_ panel = await OpenNoiseReductionAsync(NoiseReductionKeep.VoiceOnly);
        await CaptureNoiseAsync(panel, "unavailable");

        TabStripItem[] words = [.. NoiseView(panel).GetVisualDescendants().OfType<TabStripItem>()];
        Assert.Multiple(() =>
        {
            Assert.That(NoiseModel(panel).Status.Value?.Text, Is.EqualTo("このパソコンでは「声だけ」を使えません"));
            Assert.That(words.Select(word => word.IsEnabled), Is.EqualTo(new[] { false, true }));
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task An_export_says_that_it_downloads_the_model_of_the_voices_first()
    {
        using var theme = new DarkBorderTheme();
        await TestReset.ResetShellAsync();
        using var host = new VoiceModelHost();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("voice-export", seconds: 2, filled: 0);
        try
        {
            harness.Panel.Close();
            await TestShell.AddElementAsync(harness.Editor, CreateNoisySound, MediaTime.Zero, MediaTime.FromSeconds(2));
            harness.Scene.Children[0].Name.Value = "店内";
            await harness.OpenPanelAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.Checking.IsCompleted && harness.Panel.Notices.Count > 0);

            Assert.Multiple(() =>
            {
                Assert.That(harness.Notices, Does.Contain("「店内」のノイズ除去のモデルがまだありません。書き出しの前にダウンロードします。"));
                Assert.That(harness.Panel.CanExport.Value, Is.True, "The download does not keep the export from starting.");
            });
        }
        finally
        {
            harness.Panel.Close();
            ExportPanelHarness.RemoveEncoders();
        }

        static SourceSound CreateNoisySound()
        {
            var sound = new SourceSound();
            ((AudioEffectGroup)sound.Effect.Value!).Children.Add(new NoiseReductionEffect { Keep = { Value = NoiseReductionKeep.VoiceOnly } });
            return sound;
        }
    }

    private static async Task<Panel_> OpenNoiseReductionAsync(NoiseReductionKeep keep)
    {
        Panel_ panel = await Panel_.OpenAsync(() =>
        {
            var sound = new SourceSound();
            ((AudioEffectGroup)sound.Effect.Value!).Children.Add(new NoiseReductionEffect { Keep = { Value = keep } });
            return sound;
        });
        panel.Window.Width = 375;
        ((AudioEffectEditorViewModel)panel.EffectRows[0].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
        return panel;
    }

    private static NoiseReductionEffect NoiseEffect(Panel_ panel)
        => (NoiseReductionEffect)((AudioEffectGroup)((SourceSound)panel.Object).Effect.Value!).Children[0];

    private static NoiseReductionPropertiesEditor NoiseView(Panel_ panel)
        => panel.View.GetVisualDescendants().OfType<NoiseReductionPropertiesEditor>().Single();

    private static NoiseReductionPropertiesViewModel NoiseModel(Panel_ panel) => (NoiseReductionPropertiesViewModel)NoiseView(panel).DataContext!;

    private static string[] ShownNoiseNames(Panel_ panel)
        => [.. NoiseView(panel).GetVisualDescendants().OfType<PropertyEditor>().Where(editor => editor.IsEffectivelyVisible).Select(editor => editor.Header!)];

    private static void ChooseSounds(Panel_ panel, NoiseReductionKeep keep)
    {
        var strip = NoiseView(panel).GetVisualDescendants().OfType<NoiseReductionKeepEditor>().Single().GetVisualDescendants().OfType<TabStrip>().Single();
        strip.SelectedIndex = (int)keep;
        HeadlessTestHelpers.Render(4);
    }

    private static async Task<EffectStatus> NoiseStatusAsync(Panel_ panel, Func<EffectStatus, bool> condition)
    {
        EffectStatus? found = null;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return (found = NoiseModel(panel).Status.Value) is not null && condition(found);
        });
        HeadlessTestHelpers.Render(4);
        return found!;
    }

    private static void ClickNoise(Panel_ panel, string button)
    {
        NoiseView(panel).GetVisualDescendants().OfType<Button>().Single(item => item.Name == button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(2);
    }

    private static async Task CaptureNoiseAsync(Panel_ panel, string name)
    {
        if (HeadlessCapture.IsRequested)
            await panel.RestAsync();
        HeadlessTestHelpers.Render(4);
        HeadlessCapture.SaveIfRequested(panel.View, "NoiseReduction", name);
    }

    // The service of the application, on a computer that has ONNX Runtime but not the model, whose server sends 4 MB of it and then hardly any more.
    internal sealed class VoiceModelHost : IDisposable
    {
        private const int Sent = 4 * 1024 * 1024;
        private readonly string _home = Directory.CreateTempSubdirectory("beutl_voices_").FullName;
        private readonly RuntimeComponentManager _components;

        public VoiceModelHost(bool hasRuntime = true, bool isRuntimeInstalled = true)
        {
            _components = new RuntimeComponentManager(_home, () => new FakeServer((_, _) => IsBroken
                ? throw new HttpRequestException(HttpRequestError.ConnectionError, "The server is away.")
                : Task.FromResult(FakeServer.Ok(new Slow()))));
            if (hasRuntime)
            {
                // It is only looked at, as the model does not arrive.
                OnnxRuntimeDistribution distribution = OnnxRuntimeDistribution.Current ?? OnnxRuntimeDistribution.Get("linux", System.Runtime.InteropServices.Architecture.X64)!;
                string folder = Path.Combine(HomeLayout.GetPath(_home, HomeLayout.OnnxRuntime), $"{distribution.Version}-{distribution.Platform}");
                if (isRuntimeInstalled)
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, OnnxRuntimeComponent.MarkerName), "{}");
                    File.WriteAllText(Path.Combine(folder, OnnxRuntimeLibrary.LibraryName), "");
                }

                _components.Register(new OnnxRuntimeComponent(_home, distribution));
            }

            Service = VoiceIsolationService.Create(_components, _home);
            ((TestApp)Application.Current!).Voices = Service;
        }

        public VoiceIsolationService Service { get; }

        public RuntimeComponentInstaller Runtime => _components.Find("onnxruntime")!;

        public bool IsBroken { get; set; }

        // Puts the model where the download would. The service sees it with the next bytes that arrive, and nothing can be isolated with it.
        public void Arrive()
        {
            var model = new VoiceModelComponent(_home);
            string folder = Path.Combine(HomeLayout.GetPath(_home, HomeLayout.SpeechModels), "voice-isolation", "1");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "beutl-speech.json"), "{}");
            Assert.That(model.InstalledDirectory, Is.EqualTo(folder));
        }

        public void Dispose()
        {
            ((TestApp)Application.Current!).Voices = null;
            Service.StopDownload();
            _components.Dispose();
            Directory.Delete(_home, recursive: true);
        }

        private sealed class Slow : Stream
        {
            private int _position;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => _position; set => throw new NotSupportedException(); }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int count = Math.Min(buffer.Length, Sent - _position);
                if (count <= 0)
                {
                    // How far it is, is only told with something that arrives, and not every time.
                    await Task.Delay(120, cancellationToken);
                    count = 1;
                }

                buffer.Span[..count].Clear();
                _position += count;
                return count;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
