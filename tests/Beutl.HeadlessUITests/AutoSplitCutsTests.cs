using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Beutl.Audio;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AutoSplitTab.ViewModels;
using Beutl.Editor.Components.AutoSplitTab.Views;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class AutoSplitCutsTests
{
    [AvaloniaTest]
    public Task SmartMagnify_resets_the_cut_range() => WithPreview(SmartMagnify.CheckAnalysisReset);

    [AvaloniaTest]
    public Task RendersCandidatesOnTheClip() => WithPreview((view, _) =>
    {
        Assert.That(view.FindControl<Button>("ApplyButton")!.IsEffectivelyEnabled, Is.True);
        Assert.That(view.FindControl<ComboBox>("CutModeBox")!.ItemCount, Is.EqualTo(2));
        Assert.That(view.FindControl<NumberSliderEditor<float>>("CutThresholdField"), Is.Not.Null);
        Assert.That(view.FindControl<NumberSliderEditor<int>>("CutMinimumField"), Is.Not.Null);
        Assert.That(view.FindInPreview<CutPreviewControl>("Differences"), Is.Not.Null);
        HeadlessCapture.SaveIfRequested(view, string.Empty, "detect-cuts");
    });

    private static async Task WithPreview(Action<AutoSplitTabView, CutDetectionViewModel> check)
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("detect-cuts-preview");
        string path = Path.Combine(TestShell.ProjectRoot(editor), "shots.testcuts");
        File.WriteAllBytes(path, []);
        var decoder = new Moq.Mock<IDecoderInfo>();
        decoder.Setup(d => d.IsSupported(path)).Returns(true);
        decoder.Setup(d => d.VideoExtensions()).Returns([".testcuts"]);
        decoder.Setup(d => d.AudioExtensions()).Returns([]);
        decoder.Setup(d => d.Open(path, Moq.It.IsAny<MediaOptions>())).Returns(() => new ShotReader());
        TestShell.Decoders.Register(decoder.Object);
        try
        {
            var source = new VideoSource();
            source.ReadFrom(new Uri(path));
            var element = new Element
            {
                Start = { Value = MediaTime.Zero },
                Length = { Value = MediaTime.FromSeconds(3) },
                Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "shots.belm")),
                Name = { Value = "Interview_Take1" },
            };
            element.Objects.Add(new SourceVideo { Source = { Value = source } });
            scene.AddChild(element, ElementOverlapHandling.Auto, true);

            using var tab = new AutoSplitTabViewModel(editor);
            tab.Show(element);
            CutDetectionViewModel model = tab.Cuts();
            await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsBusy.Value);
            Assert.That(model.Candidates, Has.Count.EqualTo(2), model.Status.Value);

            var view = new AutoSplitTabView { DataContext = tab };
            var window = new Window { Content = view, Width = 900, Height = 430 };
            window.Show();
            try
            {
                HeadlessTestHelpers.Render(30);
                check(view, model);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder.Object);
        }
    }

    // The video has no sound itself, and its sound no video, but they are linked.
    [AvaloniaTest]
    public async Task A_video_opens_with_its_cuts_and_its_sound_with_the_silences()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("auto-split-kinds");
        string path = Path.Combine(TestShell.ProjectRoot(editor), "kinds.testcuts");
        File.WriteAllBytes(path, []);
        var decoder = new Moq.Mock<IDecoderInfo>();
        decoder.Setup(d => d.IsSupported(path)).Returns(true);
        decoder.Setup(d => d.VideoExtensions()).Returns([".testcuts"]);
        decoder.Setup(d => d.AudioExtensions()).Returns([]);
        decoder.Setup(d => d.Open(path, Moq.It.IsAny<MediaOptions>())).Returns(() => new ShotReader());
        TestShell.Decoders.Register(decoder.Object);
        try
        {
            var source = new VideoSource();
            source.ReadFrom(new Uri(path));
            var video = new Element { Length = { Value = MediaTime.FromSeconds(3) }, Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "video.belm")) };
            video.Objects.Add(new SourceVideo { Source = { Value = source } });
            var sound = new Element { Length = { Value = MediaTime.FromSeconds(3) }, ZIndex = { Value = 1 }, Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "sound.belm")) };
            sound.Objects.Add(new SceneSound { ReferencedScene = { Value = new Scene(100, 100, "audio") { Duration = { Value = MediaTime.FromSeconds(3) } } } });
            scene.AddChild(video, ElementOverlapHandling.Auto, true);
            scene.AddChild(sound, ElementOverlapHandling.Auto, true);
            scene.Groups.Add([video.Id.Value, sound.Id.Value]);

            using var tab = new AutoSplitTabViewModel(editor);
            tab.Show(sound);
            Assert.That(tab.Kind.Value, Is.EqualTo(AutoSplitKind.Silence));
            tab.Show([video, sound], video);
            Assert.Multiple(() =>
            {
                Assert.That(tab.Kind.Value, Is.EqualTo(AutoSplitKind.Cuts));
                Assert.That(tab.HasBothKinds.Value, Is.True);
                Assert.That(tab.Target, Is.SameAs(video));
            });
            AutoSplitBatch cuts = tab.Current.Value!;
            await HeadlessTestHelpers.WaitUntilAsync(() => !cuts.Items[0].IsReading.Value);
            tab.Cuts.MinimumMilliseconds.Value = 1500;

            var view = new AutoSplitTabView { DataContext = tab };
            var window = new Window { Content = view, Width = 357, Height = 396 };
            window.Show();
            try
            {
                HeadlessTestHelpers.Render(5);
                HeadlessTestHelpers.Click(view.FindControl<TabStripItem>("SilenceKind")!, null, MouseButton.Left, move: true, ticks: 5);
                Assert.That(tab.Target, Is.SameAs(sound));
                Assert.That(view.FindControl<Control>("SilenceFields")!.IsVisible, Is.True);
                Assert.That(view.FindControl<Control>("CutFields")!.IsVisible, Is.False);
                HeadlessTestHelpers.Click(view.FindControl<TabStripItem>("CutsKind")!, null, MouseButton.Left, move: true, ticks: 5);
                Assert.That(tab.Current.Value, Is.SameAs(cuts), "what was found is still there");
                Assert.That(tab.Cuts.MinimumMilliseconds.Value, Is.EqualTo(1500));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder.Object);
        }
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task ApplyingShowsTheSaveUntilItFinishes(bool markers, bool fail)
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("detect-cuts-save");
        string path = Path.Combine(TestShell.ProjectRoot(editor), "saved.testcuts");
        File.WriteAllBytes(path, []);
        var decoder = new Moq.Mock<IDecoderInfo>();
        decoder.Setup(d => d.IsSupported(path)).Returns(true);
        decoder.Setup(d => d.VideoExtensions()).Returns([".testcuts"]);
        decoder.Setup(d => d.AudioExtensions()).Returns([]);
        decoder.Setup(d => d.Open(path, Moq.It.IsAny<MediaOptions>())).Returns(() => new ShotReader());
        TestShell.Decoders.Register(decoder.Object);
        try
        {
            var source = new VideoSource();
            source.ReadFrom(new Uri(path));
            var element = new Element
            {
                Start = { Value = MediaTime.Zero },
                Length = { Value = MediaTime.FromSeconds(3) },
                Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "saved.belm")),
            };
            element.Objects.Add(new SourceVideo { Source = { Value = source } });
            scene.AddChild(element, ElementOverlapHandling.Auto, true);
            editor.HistoryManager.Commit("Setup");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            using (await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None)) { }

            using var tab = new AutoSplitTabViewModel(editor);
            tab.Show(element);
            CutDetectionViewModel model = tab.Cuts();
            await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsBusy.Value);
            model.Settings.ModeIndex.Value = markers ? 1 : 0;

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            string written = markers ? ".scene" : ".belm";
            using var faults = StorageWriteTransaction.InjectFaultsForTesting((step, target) =>
            {
                if (step != StorageWriteStep.Replace || !target.EndsWith(written, StringComparison.Ordinal)
                    || !started.TrySetResult()) return;
                if (!release.Wait(TestLimits.Hang)) throw new TimeoutException();
                if (fail) throw new IOException("Injected save failure");
            });

            Task applying = tab.ApplyAsync();
            try
            {
                Task first = await Task.WhenAny(started.Task, applying).WaitAsync(TestLimits.Hang);
                Assert.That(first, Is.SameAs(started.Task), model.Status.Value);
                await HeadlessTestHelpers.WaitUntilAsync(() => model.IsBusy.Value);
                Assert.Multiple(() =>
                {
                    Assert.That(tab.Current.Value!.IsApplying.Value, Is.True);
                    Assert.That(model.Status.Value, Does.Contain(Strings.SilenceSplit_Saving));
                });
            }
            finally
            {
                release.Set();
                await applying;
            }

            Assert.Multiple(() =>
            {
                Assert.That(model.IsBusy.Value || tab.Current.Value!.IsApplying.Value, Is.False);
                Assert.That(model.Status.Value, fail
                    ? Does.StartWith(MessageStrings.UnableToSaveFile).And.Contain("Injected save failure")
                    : Is.EqualTo(markers ? string.Format(Strings.CutDetection_MarkersAdded, 2) : Strings.Completed));
            });
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder.Object);
        }
    }

    [AvaloniaTest]
    public async Task ChangingTheSettingsUpdatesTheCountAndThePlot()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("detect-cuts-settings");
        string path = Path.Combine(TestShell.ProjectRoot(editor), "graded.testcuts");
        File.WriteAllBytes(path, []);
        var decoder = new Moq.Mock<IDecoderInfo>();
        decoder.Setup(d => d.IsSupported(path)).Returns(true);
        decoder.Setup(d => d.VideoExtensions()).Returns([".testcuts"]);
        decoder.Setup(d => d.AudioExtensions()).Returns([]);
        // 0 %, 50 % and 75 % bright pixels: the cut at 1 s scores 0.5 and the one at 2 s 0.25.
        decoder.Setup(d => d.Open(path, Moq.It.IsAny<MediaOptions>())).Returns(() => new GradedShotReader());
        TestShell.Decoders.Register(decoder.Object);
        try
        {
            var source = new VideoSource();
            source.ReadFrom(new Uri(path));
            var element = new Element
            {
                Start = { Value = MediaTime.Zero },
                Length = { Value = MediaTime.FromSeconds(3) },
                Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "graded.belm")),
            };
            element.Objects.Add(new SourceVideo { Source = { Value = source } });
            scene.AddChild(element, ElementOverlapHandling.Auto, true);

            using var tab = new AutoSplitTabViewModel(editor);
            tab.Show(element);
            CutDetectionViewModel model = tab.Cuts();
            await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsBusy.Value);

            var view = new AutoSplitTabView { DataContext = tab };
            var window = new Window { Content = view, Width = 900, Height = 430 };
            window.Show();
            try
            {
                HeadlessTestHelpers.Render(10);
                var preview = view.FindInPreview<CutPreviewControl>("Differences");
                var status = view.FindControl<TextBlock>("StatusText")!;
                var apply = view.FindControl<Button>("ApplyButton")!;
                Assert.That(preview.Cuts, Has.Count.EqualTo(1), model.Status.Value);
                Assert.That(status.Text, Is.EqualTo(string.Format(Strings.CutDetection_Summary, 1)));

                // A dock re-attaches its tab views; the view must keep following the analysis.
                window.Content = null;
                HeadlessTestHelpers.Render(2);
                window.Content = view;
                HeadlessTestHelpers.Render(2);

                view.FindControl<NumberSliderEditor<float>>("CutThresholdField")!.Type(0.2f);
                HeadlessTestHelpers.Render(2);
                Assert.Multiple(() =>
                {
                    Assert.That(preview.Cuts, Has.Count.EqualTo(2));
                    Assert.That(preview.Threshold, Is.EqualTo(0.2).Within(1e-9));
                    Assert.That(status.Text, Is.EqualTo(string.Format(Strings.CutDetection_Summary, 2)));
                    Assert.That(apply.IsEffectivelyEnabled, Is.True);
                });

                view.FindControl<NumberSliderEditor<int>>("CutMinimumField")!.Type(1500);
                HeadlessTestHelpers.Render(2);
                Assert.Multiple(() =>
                {
                    Assert.That(preview.Cuts, Has.Count.EqualTo(1));
                    Assert.That(status.Text, Is.EqualTo(string.Format(Strings.CutDetection_Summary, 1)));
                });

                view.FindControl<NumberSliderEditor<float>>("CutThresholdField")!.Type(0.9f);
                HeadlessTestHelpers.Render(2);
                Assert.Multiple(() =>
                {
                    Assert.That(preview.Cuts, Is.Empty);
                    Assert.That(status.Text, Is.EqualTo(Strings.CutDetection_None));
                    Assert.That(apply.IsEffectivelyEnabled, Is.False);
                });
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder.Object);
        }
    }

    private sealed class GradedShotReader : MediaReader
    {
        private static readonly double[] s_brightShare = [0, 0.5, 0.75];
        private readonly VideoStreamInfo _videoInfo = new("cut-test", 90, new PixelSize(64, 36), new Rational(30, 1));
        private readonly AudioStreamInfo _audioInfo = new("cut-test", Rational.Zero, 44100, 2);

        public override VideoStreamInfo VideoInfo => _videoInfo;
        public override AudioStreamInfo AudioInfo => _audioInfo;
        public override bool HasVideo => true;
        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            if (frame < 0 || frame >= _videoInfo.NumFrames)
            {
                image = null;
                return false;
            }

            var bitmap = new Bitmap(64, 36);
            Span<Bgra8888> pixels = bitmap.GetPixelSpan<Bgra8888>();
            int bright = (int)(pixels.Length * s_brightShare[frame / 30]);
            pixels[..bright].Fill(new Bgra8888(240, 240, 240, 255));
            pixels[bright..].Fill(new Bgra8888(16, 16, 16, 255));
            image = Ref<Bitmap>.Create(bitmap);
            return true;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }

    private sealed class ShotReader : MediaReader
    {
        private static readonly (byte R, byte G, byte B)[] s_colors = [(210, 58, 44), (20, 132, 86), (44, 78, 180)];
        private readonly VideoStreamInfo _videoInfo = new("cut-test", 90, new PixelSize(64, 36), new Rational(30, 1));
        private readonly AudioStreamInfo _audioInfo = new("cut-test", Rational.Zero, 44100, 2);

        public override VideoStreamInfo VideoInfo => _videoInfo;
        public override AudioStreamInfo AudioInfo => _audioInfo;
        public override bool HasVideo => true;
        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            if (frame < 0 || frame >= _videoInfo.NumFrames)
            {
                image = null;
                return false;
            }

            (byte r, byte g, byte b) = s_colors[frame / 30];
            var bitmap = new Bitmap(64, 36);
            bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(r, g, b, 255));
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
