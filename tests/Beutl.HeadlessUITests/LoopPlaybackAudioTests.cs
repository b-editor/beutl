using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using NAudio.Wave;
using AudioBuffer = Beutl.Audio.AudioBuffer;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class LoopPlaybackAudioTests
{
    private const int SampleRate = 48000;
    private const int FrameRate = 30;
    private const int SamplesPerFrame = SampleRate / FrameRate;
    private const int Lookahead = SampleRate / 100;
    private const int RangeStart = 3 * SamplesPerFrame;
    private const int RangeEnd = 10 * SamplesPerFrame;

    [Test]
    public void A_pass_can_be_added_without_observers()
    {
        var first = new PlaybackRange(0, 1);
        var next = new PlaybackRange(4, 6);
        var loop = new LoopPlayback(first, new Rational(10), SampleRate, () => next);

        using AudioBuffer audio = loop.ComposeAudio(MediaTime.FromSamples(SampleRate / 10, SampleRate), 1,
            (_, _) => new AudioBuffer(SampleRate, 1, SampleRate / 10));

        int position = loop.GetPosition(MediaTime.FromSamples(SampleRate / 10, SampleRate), out var pass);
        Assert.That(audio.SampleCount, Is.EqualTo(SampleRate / 10));
        Assert.That(position, Is.EqualTo(1));
        Assert.That(pass.Range, Is.EqualTo(next));
    }

    // Starting 9,592 samples before the range end puts the first wrap 8 samples before a buffer boundary.
    [AvaloniaTest]
    [TestCase(RangeStart)]
    [TestCase(RangeEnd - 9592)]
    public void A_range_loop_plays_on_time_and_drains_the_lookahead_before_each_wrap(int firstSample)
    {
        int[] impulses =
        [
            RangeStart - 1, RangeStart, RangeStart + 1000, 8000, RangeEnd - Lookahead, RangeEnd - 1, RangeEnd
        ];
        DirectoryInfo directory = Directory.CreateTempSubdirectory("beutl-loop-latency-");
        var decoder = new WaveDecoderInfo();
        TestShell.Decoders.Register(decoder);
        try
        {
            const int frames = 12 * SamplesPerFrame;
            string path = Path.Combine(directory.FullName, "impulses.wav");
            using (var wave = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2)))
            {
                var samples = new float[frames * 2];
                foreach (int impulse in impulses)
                    (samples[2 * impulse], samples[2 * impulse + 1]) = (0.125f, -0.0625f);
                wave.WriteSamples(samples, 0, samples.Length);
            }

            var scene = new Scene(32, 32, "loop-latency")
            {
                Duration = { Value = MediaTime.FromSamples(frames, SampleRate) },
                FrameRate = { Value = new Rational(FrameRate) },
                SampleRate = { Value = SampleRate },
            };
            AddSound(scene, path, frames, effect: null);
            AddSound(scene, path, frames, new LimiterEffect { Lookahead = { Value = 10f }, Threshold = { Value = 0f } });
            using var composer = new SceneComposer(scene, new SceneRenderServices(TestShell.FontManager, TestShell.Decoders))
            {
                SampleRate = SampleRate,
                ChannelLayout = AudioChannelLayout.Stereo,
            };
            var range = new PlaybackRange(RangeStart / SamplesPerFrame, RangeEnd / SamplesPerFrame);
            var loop = new LoopPlayback(range, new Rational(FrameRate), SampleRate, () => range,
                MediaTime.FromSamples(firstSample, SampleRate));
            MediaTime sceneEnd = scene.Start.Value + scene.Duration.Value;

            // Two whole passes after the first one, composed in the loop's own buffers.
            int count = RangeEnd - firstSample + 2 * (RangeEnd - RangeStart);
            int bufferSamples = (int)LoopPlayback.BufferDuration.ToSamples(SampleRate, MidpointRounding.AwayFromZero);
            var left = new List<float>();
            var right = new List<float>();
            while (left.Count < count)
            {
                using AudioBuffer audio = loop.ComposeAudio(MediaTime.FromSamples(left.Count, SampleRate), 2,
                    (slice, passEnd) => PlayerViewModel.ComposeLoopAudio(composer, slice, passEnd, sceneEnd, generation: 1));
                Assert.That(audio.SampleCount, Is.EqualTo(bufferSamples));
                left.AddRange(audio.GetChannelData(0).ToArray());
                right.AddRange(audio.GetChannelData(1).ToArray());
            }

            int SourceSample(int output) => output < RangeEnd - firstSample
                ? firstSample + output
                : RangeStart + (output - (RangeEnd - firstSample)) % (RangeEnd - RangeStart);
            bool[] heard = [.. Enumerable.Range(0, count).Select(i => impulses.Contains(SourceSample(i)))];
            Assert.Multiple(() =>
            {
                Assert.That(left.Take(count), Is.EqualTo(heard.Select(x => x ? 0.25f : 0f)), "Left");
                Assert.That(right.Take(count), Is.EqualTo(heard.Select(x => x ? -0.125f : 0f)), "Right");
            });
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
            directory.Delete(recursive: true);
        }
    }

    private static void AddSound(Scene scene, string path, int frames, AudioEffect? effect)
    {
        var element = new Element
        {
            Length = { Value = MediaTime.FromSamples(frames, SampleRate) },
            ZIndex = { Value = scene.Children.Count },
        };
        element.AddObject(new SourceSound { Source = { Value = SoundSource.Open(path) }, Effect = { Value = effect } });
        scene.Children.Add(element);
    }
}
