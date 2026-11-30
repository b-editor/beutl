using System.Reactive.Linq;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.AudioVisualizerTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Extensibility;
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
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("paused-audio-window", duration: MediaTime.FromSeconds(4));
        PlaybackAudioReadProbe[] sounds = [AddProbe(scene, 0), AddProbe(scene, 1), AddProbe(scene, 3)];
        IPreviewPlayer preview = editor.Player;

        AudioFrameSnapshot? first = await preview.ComposeAudioWindowAsync(MediaTime.FromSeconds(0.5), MediaTime.FromSeconds(0.5))
            .WaitAsync(TimeSpan.FromSeconds(10));
        AudioFrameSnapshot? second = await preview.ComposeAudioWindowAsync(MediaTime.FromSeconds(3), MediaTime.FromSeconds(0.5))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(sounds.Select(sound => sound.BlockStartsByGraph.Count), Is.EqualTo(new[] { 1, 0, 1 }),
                "the sound between the windows is never built, and each window's sound once");
            Assert.That(first?.StartTime, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(first?.Interleaved[0], Is.EqualTo(0.25f));
            Assert.That(second?.StartTime, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(second?.Interleaved[0], Is.EqualTo(0.25f));
        });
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
            await HeadlessTestHelpers.WaitUntilAsync(() => player.Invocations.Any(i => i.Method.Name.StartsWith("ComposeAudio")),
                message: "the paused visualizer should compose its window");

            player.Verify(p => p.ComposeAudioWindowAsync(It.IsAny<MediaTime>(), It.IsAny<MediaTime>(), It.IsAny<CancellationToken>()),
                Times.AtLeastOnce());
            player.Verify(p => p.ComposeAudioAsync(It.IsAny<MediaTime>(), It.IsAny<MediaTime>(), It.IsAny<CancellationToken>()),
                Times.Never());
        }
        finally { visualizer.Dispose(); }
    }

    private static PlaybackAudioReadProbe AddProbe(Scene scene, double start)
    {
        var sound = new PlaybackAudioReadProbe();
        var element = new Element { Start = { Value = MediaTime.FromSeconds(start) }, Length = { Value = MediaTime.FromSeconds(1) } };
        element.AddObject(sound);
        scene.Children.Add(element);
        return sound;
    }
}
