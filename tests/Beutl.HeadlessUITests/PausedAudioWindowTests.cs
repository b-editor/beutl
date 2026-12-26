using System.Reactive.Linq;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Editor.Components.AudioVisualizerTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// A paused visualizer composes windows that jump with the playhead. The editor's composer would read each one on to the
// scene end, rebuilding every sound there once a sound has a fixed latency, so a window is composed on its own (#4929).
[TestFixture]
[NonParallelizable]
public sealed class PausedAudioWindowTests
{
    [AvaloniaTest]
    public async Task Two_windows_apart_build_only_the_sounds_in_them()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "paused-audio-window",
            duration: MediaTime.FromSeconds(4)
        );
        PlaybackAudioReadProbe[] sounds = [AddProbe(scene, 0), AddProbe(scene, 1.5), AddProbe(scene, 3)];
        IPreviewPlayer preview = editor.Player;

        AudioFrameSnapshot? first = await preview
            .ComposeAudioWindowAsync(MediaTime.FromSeconds(0.5), MediaTime.FromSeconds(0.5))
            .WaitAsync(TimeSpan.FromSeconds(10));
        AudioFrameSnapshot? second = await preview
            .ComposeAudioWindowAsync(MediaTime.FromSeconds(3), MediaTime.FromSeconds(0.5))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(
                sounds.Select(sound => sound.BlockStartsByGraph.Count),
                Is.EqualTo(new[] { 1, 0, 1 }),
                "the sound between the windows, past the latency the first one reads on, is never built"
            );
            Assert.That(first?.StartTime, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(first?.Interleaved[0], Is.EqualTo(0.25f));
            Assert.That(second?.StartTime, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(second?.Interleaved[0], Is.EqualTo(0.25f));
        });
    }

    // A lookahead limiter lowers its gain before a loud sound comes, so a window that ends just before one reads on
    // past its end, as the editor's composer reading to the scene end does.
    [AvaloniaTest]
    public async Task A_lookahead_sees_the_sound_after_the_window()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "paused-audio-lookahead",
            duration: MediaTime.FromSeconds(2)
        );
        AddStepClip(scene, start: 0, length: 2, loudFrom: 1.002, lookahead: 5);

        (float[] window, float[] sceneEnd) = await ComposeBothWaysAsync(editor);

        Assert.Multiple(() =>
        {
            Assert.That(sceneEnd[^1], Is.LessThan(0.099f), "the limiter lowers the end of the window");
            Assert.That(window, Is.EqualTo(sceneEnd).Within(1e-6f));
        });
    }

    // The window aligns its clips to the largest latency it reads, the scene-end path to the largest up to the scene
    // end; each pads a clip to its target and skips the target, so a later clip with more latency changes nothing.
    [AvaloniaTest]
    [TestCase(1.003)]
    [TestCase(1.5)]
    public async Task A_later_clip_with_more_latency_leaves_the_window_as_it_is(double laterClip)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "paused-audio-latency",
            duration: MediaTime.FromSeconds(2)
        );
        AddStepClip(scene, start: 0, length: 1.1, loudFrom: 1.002, lookahead: 5);
        AddStepClip(scene, start: laterClip, length: 0.4, loudFrom: 0, lookahead: 20);

        (float[] window, float[] sceneEnd) = await ComposeBothWaysAsync(editor);

        Assert.That(window, Is.EqualTo(sceneEnd).Within(1e-6f));
    }

    [AvaloniaTest]
    public async Task The_visualizer_composes_each_paused_window_on_its_own()
    {
        var player = new Mock<IPreviewPlayer>();
        player.Setup(p => p.IsPlaying).Returns(new ReactivePropertySlim<bool>(false));
        player.Setup(p => p.AudioFramePushed).Returns(Observable.Never<AudioFrameSnapshot>());
        var clock = new Mock<IEditorClock>();
        clock.Setup(c => c.CurrentTime).Returns(new ReactivePropertySlim<MediaTime>(MediaTime.FromSeconds(2)));
        var context = new Mock<IEditorContext>();
        context.Setup(c => c.GetService(typeof(IPreviewPlayer))).Returns(player.Object);
        context.Setup(c => c.GetService(typeof(IEditorClock))).Returns(clock.Object);
        var visualizer = new AudioVisualizerTabViewModel(context.Object);
        try
        {
            visualizer.IsSelected.Value = true;
            await HeadlessTestHelpers.WaitUntilAsync(
                () => player.Invocations.Any(i => i.Method.Name.StartsWith("ComposeAudio")),
                message: "the paused visualizer should compose its window"
            );

            player.Verify(
                p =>
                    p.ComposeAudioWindowAsync(
                        It.IsAny<MediaTime>(),
                        It.IsAny<MediaTime>(),
                        It.IsAny<CancellationToken>()
                    ),
                Times.AtLeastOnce()
            );
            player.Verify(
                p => p.ComposeAudioAsync(It.IsAny<MediaTime>(), It.IsAny<MediaTime>(), It.IsAny<CancellationToken>()),
                Times.Never()
            );
        }
        finally
        {
            visualizer.Dispose();
        }
    }

    // The window from 0.9 s to 1 s composed on its own and on the editor's composer, which reads on to the scene end.
    private static async Task<(float[] Window, float[] SceneEnd)> ComposeBothWaysAsync(EditViewModel editor)
    {
        IPreviewPlayer preview = editor.Player;
        MediaTime start = MediaTime.FromSeconds(0.9);
        MediaTime duration = MediaTime.FromSeconds(0.1);
        AudioFrameSnapshot? window = await preview
            .ComposeAudioWindowAsync(start, duration)
            .WaitAsync(TimeSpan.FromSeconds(10));
        AudioFrameSnapshot? sceneEnd = await preview
            .ComposeAudioAsync(start, duration)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(window, Is.Not.Null);
        Assert.That(sceneEnd, Is.Not.Null);
        return (window!.Interleaved, sceneEnd!.Interleaved);
    }

    private static void AddStepClip(Scene scene, double start, double length, double loudFrom, float lookahead)
    {
        var sound = new StepAudioSound { StepTime = MediaTime.FromSeconds(loudFrom) };
        ((AudioEffectGroup)sound.Effect.Value!).Children.Add(
            new LimiterEffect { Threshold = { Value = -12 }, Lookahead = { Value = lookahead } }
        );
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
        };
        element.AddObject(sound);
        scene.Children.Add(element);
    }

    private static PlaybackAudioReadProbe AddProbe(Scene scene, double start)
    {
        var sound = new PlaybackAudioReadProbe();
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(1) },
        };
        element.AddObject(sound);
        scene.Children.Add(element);
        return sound;
    }
}

// A clip that is quiet until StepTime and loud from then on, through the effects of a sound.
public sealed partial class StepAudioSound : Sound
{
    public StepAudioSound() => ScanProperties<StepAudioSound>();

    internal MediaTime StepTime { get; set; }

    public override void Compose(AudioContext context, Sound.Resource resource) =>
        ComposeOutputStages(context, context.AddNode(new StepNode(StepTime)), AudioChannelLayout.Stereo);

    public partial class Resource
    {
        public override SoundSource.Resource? GetSoundSource() => null;
    }

    private sealed class StepNode(MediaTime step) : AudioNode
    {
        public override AudioBuffer Process(AudioProcessContext context)
        {
            int count = context.GetSampleCount();
            var buffer = new AudioBuffer(context.SampleRate, 2, count);
            long first = context.TimeRange.Start.ToSamples(context.SampleRate, MidpointRounding.AwayFromZero);
            long loud = step.ToSamples(context.SampleRate, MidpointRounding.AwayFromZero);
            for (int ch = 0; ch < buffer.ChannelCount; ch++)
            {
                Span<float> data = buffer.GetChannelData(ch);
                for (int i = 0; i < count; i++)
                    data[i] = first + i >= loud ? 1f : 0.1f;
            }

            return buffer;
        }
    }
}
