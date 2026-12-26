using System.Reactive.Subjects;
using Beutl.Audio;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Audio;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Editor;

[NonParallelizable]
public class SampleProviderImplTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    // Sound and picture begin together on the frame the preview begins at (#6258).
    [Test]
    public void Samples_of_a_scene_that_starts_between_frames_begin_at_its_first_frame()
    {
        const int rate = 48000;
        const int samplesPerFrame = 1600;
        static float Value(int ch, int i) => ((i * 17 + ch * 11) % 101 - 50) / 256f;
        AudioTestWaves.WithTemporaryWave(rate, 16000, Value, source =>
        {
            var frameRate = new Rational(30);
            // 2.7 frames to 8 frames: the export holds frames 3 to 7.
            var start = new MediaTime(MediaTime.FromFrames(1, frameRate).Flicks * 27 / 10);
            var scene = new Scene(32, 32, "export-start")
            {
                FrameRate = { Value = frameRate },
                Start = { Value = start },
                Duration = { Value = MediaTime.FromFrames(8, frameRate) - start },
            };
            var element = new Element { Length = { Value = MediaTime.FromSamples(16000, rate) } };
            element.AddObject(new SourceSound { Source = { Value = source } });
            scene.Children.Add(element);
            using var composer = new SceneComposer(
                scene,
                new SceneRenderServices(TestFonts.Manager, _decoders),
                disableResourceShare: true,
                forceOriginalSource: true
            )
            {
                SampleRate = rate,
                ChannelLayout = scene.GetChannelLayout(),
            };
            using var progress = new Subject<MediaTime>();
            using var provider = new SampleProviderImpl(scene, composer, rate, progress);

            List<float>[] actual =
            [
                [],
                [],
            ];
            while (provider.ReadNextSamples(1024).AsTask().GetAwaiter().GetResult() is { } audio)
            {
                using (audio)
                {
                    for (int ch = 0; ch < 2; ch++)
                        actual[ch].AddRange(audio.GetChannelData(ch).ToArray());
                }
            }

            Assert.That(provider.SampleCount, Is.EqualTo(5 * samplesPerFrame));
            for (int ch = 0; ch < 2; ch++)
            {
                Assert.That(
                    actual[ch].Take((int)provider.SampleCount),
                    Is.EqualTo(Enumerable.Range(3 * samplesPerFrame, 5 * samplesPerFrame).Select(i => Value(ch, i)))
                        .Within(1e-6f)
                );
            }
        });
    }

    [TestCase(SpeakerLayout.Surround51)]
    [TestCase(SpeakerLayout.Mono)]
    [TestCase(SpeakerLayout.Stereo)]
    public void ExportMatchesTheProjectMixFoldedToStereo(SpeakerLayout layout)
    {
        const int rate = 8000;
        const int samples = 12000;
        AudioTestWaves.WithTemporaryWave(
            rate,
            samples,
            (ch, i) => ((i * 17 + ch * 11) % 101 - 50) / 256f,
            source =>
            {
                var scene = new Scene(32, 32, "export-layout")
                {
                    Duration = { Value = MediaTime.FromSamples(samples, rate) },
                    ChannelLayout = { Value = layout },
                };
                var element = new Element { Length = { Value = scene.Duration.Value } };
                element.AddObject(
                    new SourceSound
                    {
                        Source = { Value = source },
                        CenterLevel = { Value = layout == SpeakerLayout.Surround51 ? 100 : 0 },
                    }
                );
                scene.Children.Add(element);

                using var playbackComposer = new SceneComposer(
                    scene,
                    new SceneRenderServices(TestFonts.Manager, _decoders),
                    disableResourceShare: true,
                    forceOriginalSource: true
                )
                {
                    SampleRate = rate,
                    ChannelLayout = scene.GetChannelLayout(),
                };
                using var composed = playbackComposer.Compose(new TimeRange(MediaTime.Zero, scene.Duration.Value))!;
                using AudioBuffer? folded =
                    layout == SpeakerLayout.Stereo
                        ? null
                        : AudioChannelMatrix
                            .Create(scene.GetChannelLayout(), AudioChannelLayout.Stereo)
                            .Apply(composed);
                AudioBuffer expected = folded ?? composed;
                Assert.That(expected.GetChannelData(0).ToArray().Any(value => value != 0), Is.True);
                if (layout == SpeakerLayout.Surround51)
                {
                    Assert.That(composed.GetChannelData(0).ToArray(), Is.All.Zero);
                    Assert.That(composed.GetChannelData(1).ToArray(), Is.All.Zero);
                    Assert.That(composed.GetChannelData(2).ToArray().Any(value => value != 0), Is.True);
                }

                using var exportComposer = new SceneComposer(
                    scene,
                    new SceneRenderServices(TestFonts.Manager, _decoders),
                    disableResourceShare: true,
                    forceOriginalSource: true
                )
                {
                    SampleRate = rate,
                    ChannelLayout = scene.GetChannelLayout(),
                };
                using var progress = new Subject<MediaTime>();
                using var provider = new SampleProviderImpl(scene, exportComposer, rate, progress);
                List<float>[] actual =
                [
                    [],
                    [],
                ];
                // Cross the one-second compose boundary and the shorter final chunk with encoder-sized reads.
                while (provider.ReadNextSamples(1024).AsTask().GetAwaiter().GetResult() is { } audio)
                {
                    using (audio)
                    {
                        Assert.That(audio.ChannelCount, Is.EqualTo(2));
                        for (int ch = 0; ch < 2; ch++)
                            actual[ch].AddRange(audio.GetChannelData(ch).ToArray());
                    }
                }
                for (int ch = 0; ch < 2; ch++)
                {
                    Assert.That(actual[ch].Count, Is.EqualTo(12288));
                    Assert.That(
                        actual[ch].Take(samples).Select(BitConverter.SingleToInt32Bits),
                        Is.EqualTo(expected.GetChannelData(ch).ToArray().Select(BitConverter.SingleToInt32Bits))
                    );
                    Assert.That(actual[ch].Skip(samples), Is.All.Zero);
                }
                if (layout == SpeakerLayout.Mono)
                    Assert.That(
                        actual[0].Select(BitConverter.SingleToInt32Bits),
                        Is.EqualTo(actual[1].Select(BitConverter.SingleToInt32Bits))
                    );
            }
        );
    }
}
