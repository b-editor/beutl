using System.Globalization;
using System.Numerics;
using System.Reactive;
using System.Reactive.Linq;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor;

// The settings of the scene in the property tab: each applies as it is confirmed, and what the scene cannot be is turned down.
[TestFixture]
public class ScenePanelViewModelTests
{
    // Applying rebuilds the renderer, and a pause still draining the last frame no longer shows in IsPlaying.
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_setting_waits_for_the_pause_and_keeps_what_changed_meanwhile(bool isPlaying)
    {
        Scene scene = CreateScene();
        using ScenePanelViewModel panel = CreatePanel(
            scene, out CaptureSceneSettingsService service, out BlockingPreviewPlayer player, isPlaying);

        Task<bool> applying = panel.SetFrameSizeAsync(new PixelSize(800, 600));
        await player.PauseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(service.CallCount, Is.Zero);
        scene.SampleRate.Value = 96000;
        player.CompletePause();

        Assert.That(await applying.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(service.CallCount, Is.EqualTo(1));
            Assert.That(service.FrameSize, Is.EqualTo(new PixelSize(800, 600)));
            Assert.That(service.SampleRate, Is.EqualTo(96000));
        });
    }

    [Test]
    public async Task A_panel_that_closes_during_the_pause_changes_nothing()
    {
        ScenePanelViewModel panel = CreatePanel(
            CreateScene(), out CaptureSceneSettingsService service, out BlockingPreviewPlayer player);

        Task<bool> applying = panel.SetFrameSizeAsync(new PixelSize(800, 600));
        await player.PauseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        panel.Dispose();
        player.CompletePause();

        Assert.That(await applying.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        Assert.That(service.CallCount, Is.Zero);
    }

    [Test]
    public async Task What_the_scene_cannot_be_or_already_is_changes_nothing()
    {
        Scene scene = CreateScene();
        using ScenePanelViewModel panel = CreatePanel(
            scene, out CaptureSceneSettingsService service, out BlockingPreviewPlayer player);
        player.CompletePause();
        bool[] applied =
        [
            await panel.SetFrameSizeAsync(new PixelSize(0, 600)),
            await panel.SetFrameSizeAsync(new PixelSize(800, -1)),
            await panel.SetFrameSizeAsync(scene.FrameSize.Value),
            await panel.SetStartAsync("-00:00:01"),
            await panel.SetStartAsync("soon"),
            await panel.SetDurationAsync("00:00:00"),
            // A tick snaps to frame zero.
            await panel.SetDurationAsync("00:00:00.0000001"),
            await panel.SetFrameRateAsync("0"),
            await panel.SetFrameRateAsync("fast"),
            await panel.SetSampleRateAsync(0),
            await panel.SetChannelLayoutAsync(scene.ChannelLayout.Value),
            await panel.FitDurationAsync(),
            panel.SetLayerCount(0),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.All.False);
            Assert.That(service.CallCount, Is.Zero);
            Assert.That(player.PauseStarted.Task.IsCompleted, Is.False);
        });
    }

    // A scene on frames keeps its times when another setting changes, and typed frame times land on its frames (#2885).
    [TestCase("30")]
    [TestCase("30000/1001")]
    public async Task Typed_times_go_to_the_frames_and_the_others_stay(string rateText)
    {
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        Scene scene = CreateScene();
        scene.FrameRate.Value = rate;
        scene.Start.Value = MediaTime.FromFrames(1, rate);
        scene.Duration.Value = MediaTime.FromFrames(301, rate);
        using var history = new HistoryHarness(scene);
        using ScenePanelViewModel panel = CreatePanel(
            scene, out _, out BlockingPreviewPlayer player, service: new SceneSettingsService(history.History));
        player.CompletePause();

        await panel.SetFrameSizeAsync(new PixelSize(800, 480));
        (MediaTime Start, MediaTime Duration) kept = (scene.Start.Value, scene.Duration.Value);
        await panel.SetStartAsync(Truncated(MediaTime.FromFrames(2, rate)));
        await panel.SetDurationAsync(Truncated(MediaTime.FromFrames(600, rate)));

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.EqualTo((MediaTime.FromFrames(1, rate), MediaTime.FromFrames(301, rate))));
            Assert.That(scene.Start.Value, Is.EqualTo(MediaTime.FromFrames(2, rate)));
            Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromFrames(600, rate)));
        });

        // A frame time as earlier versions showed it, rounded down to a tick.
        static string Truncated(MediaTime time) => TimeSpan.FromTicks(time.ToTicks(MidpointRounding.ToNegativeInfinity)).ToString();
    }

    // A scene between two frames would export another frame than the preview shows, so a typed start goes to a frame (#6258).
    // One that was saved between two frames stays until a new one is typed.
    [Test]
    public async Task A_typed_start_goes_to_the_nearest_frame_and_a_stored_one_stays()
    {
        var rate = new Rational(30000, 1001);
        MediaTime between = new(MediaTime.FromFrames(1, rate).Flicks * 997 / 10);
        Scene scene = CreateScene();
        scene.FrameRate.Value = rate;
        scene.Start.Value = between;
        using var history = new HistoryHarness(scene);
        using ScenePanelViewModel panel = CreatePanel(
            scene, out _, out BlockingPreviewPlayer player, service: new SceneSettingsService(history.History));
        player.CompletePause();

        await panel.SetDurationAsync("00:00:05");
        MediaTime kept = scene.Start.Value;
        bool applied = await panel.SetStartAsync("00:00:05");
        // Rounds to the start that the scene has by now.
        bool again = await panel.SetStartAsync("00:00:05");

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.EqualTo(between));
            Assert.That(scene.Start.Value, Is.EqualTo(MediaTime.FromFrames(150, rate)));
            Assert.That((applied, again), Is.EqualTo((true, false)));
        });
    }

    // The player reads the volume with each buffer, so changing it does not stop playback.
    [Test]
    public void The_volume_changes_without_a_pause_and_stays_above_zero()
    {
        Scene scene = CreateScene();
        using ScenePanelViewModel panel = CreatePanel(scene, out _, out BlockingPreviewPlayer player);

        Assert.Multiple(() =>
        {
            Assert.That(panel.PreviewMasterVolume(40f), Is.EqualTo(40f));
            Assert.That(panel.PreviewMasterVolume(-1f), Is.EqualTo(40f));
            Assert.That(scene.MasterVolume.Value, Is.EqualTo(40f));
            Assert.That(player.PauseStarted.Task.IsCompleted, Is.False);
        });
    }

    [TestCase(30, 1, "30")]
    [TestCase(30000, 1001, "29.97")]
    [TestCase(24000, 1001, "23.976")]
    [TestCase(25, 2, "25/2")]
    public void A_frame_rate_is_shown_as_the_list_has_it(int numerator, int denominator, string expected)
    {
        Scene scene = CreateScene();
        scene.FrameRate.Value = new Rational(numerator, denominator);
        using ScenePanelViewModel panel = CreatePanel(scene, out _, out _);

        Assert.That(panel.FrameRate.Value, Is.EqualTo(expected));
    }

    private static Scene CreateScene() => new(640, 480, string.Empty) { Duration = { Value = MediaTime.FromSeconds(5) } };

    private static ScenePanelViewModel CreatePanel(
        Scene scene, out CaptureSceneSettingsService sceneSettingsService, out BlockingPreviewPlayer previewPlayer,
        bool isPlaying = true, ISceneSettingsService? service = null)
    {
        sceneSettingsService = new CaptureSceneSettingsService();
        previewPlayer = new BlockingPreviewPlayer(isPlaying);
        var editorContext = new TestEditorContext(scene);
        editorContext.AddService(scene);
        editorContext.AddService<ISceneSettingsService>(service ?? sceneSettingsService);
        editorContext.AddService<ITimelineOptionsProvider>(new TestTimelineOptionsProvider(scene));
        editorContext.AddService<IPreviewPlayer>(previewPlayer);
        return new ScenePanelViewModel(editorContext, scene, Observable.Return(true));
    }

    private sealed class TestTimelineOptionsProvider(Scene scene) : ITimelineOptionsProvider
    {
        public Scene Scene { get; } = scene;

        public IReactiveProperty<TimelineOptions> Options { get; } = new ReactiveProperty<TimelineOptions>(
            new TimelineOptions { MaxLayerCount = 4 });

        public IObservable<float> Scale => Options.Select(x => x.Scale);

        public IObservable<Vector2> Offset => Options.Select(x => x.Offset);
    }

    private sealed class BlockingPreviewPlayer(bool isPlaying) : IPreviewPlayer
    {
        private readonly TaskCompletionSource _pauseCompletion = new();

        public TaskCompletionSource PauseStarted { get; } = new();

        public IReadOnlyReactiveProperty<Ref<Bitmap>?> PreviewImage { get; } =
            new ReactiveProperty<Ref<Bitmap>?>((Ref<Bitmap>?)null);

        public IObservable<Unit> AfterRendered => Observable.Empty<Unit>();

        public IReadOnlyReactiveProperty<bool> IsPlaying { get; } = new ReactiveProperty<bool>(isPlaying);

        public async Task Pause()
        {
            PauseStarted.TrySetResult();
            await _pauseCompletion.Task;
        }

        public void CompletePause()
        {
            _pauseCompletion.SetResult();
        }
    }

    private sealed class CaptureSceneSettingsService : ISceneSettingsService
    {
        public int CallCount { get; private set; }

        public PixelSize FrameSize { get; private set; }

        public MediaTime Start { get; private set; }

        public MediaTime Duration { get; private set; }

        public float MasterVolume { get; private set; }

        public Rational FrameRate { get; private set; }

        public int SampleRate { get; private set; }

        public SpeakerLayout ChannelLayout { get; private set; }

        public bool Apply(Scene scene, SceneSettings settings)
        {
            CallCount++;
            FrameSize = settings.FrameSize;
            Start = settings.Start;
            Duration = settings.Duration;
            FrameRate = settings.FrameRate;
            SampleRate = settings.SampleRate;
            ChannelLayout = settings.ChannelLayout;
            MasterVolume = settings.MasterVolume;
            return true;
        }
    }
}
