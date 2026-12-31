using Beutl.Audio;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using AudioContext = Beutl.Audio.Platforms.OpenAL.AudioContext;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class OpenALAudioSinkTests
{
    [OneTimeSetUp]
    public void LoadOpenALSoft()
    {
        // Beutl plays through XAudio2 there. The variable, which the preload sets elsewhere, does away with the need for a device.
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("ALSOFT_DRIVERS") != "null")
            Assert.Ignore("Set ALSOFT_DRIVERS to null to run this on Windows.");
        OpenALPreload.EnsureLoaded();
    }

    // As when one sound is left for another, or the scene plays while a file still ends.
    [Test]
    public async Task Sounds_that_overlap_keep_to_their_own_context()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(PlayManyTimes, TaskCreationOptions.LongRunning)))
            .WaitAsync(TestLimits.Hang);

        static void PlayManyTimes()
        {
            using var audio = new AudioBuffer(44100, 2, 441);
            for (int i = 0; i < 40; i++)
            {
                using var context = new AudioContext(soft: true);
                using var sink = new OpenALAudioSink(context, AudioChannelLayout.Stereo);
                sink.QueueBuffer(audio);
                sink.QueueBuffer(audio);
                sink.Play();
                for (int j = 0; j < 20; j++)
                {
                    _ = sink.PlayedSamples;
                    if (sink.ProcessedBufferCount > 0) sink.RequeueProcessedBuffer(audio);
                    if (!sink.IsPlaying) sink.Play();
                }

                sink.Stop();
            }
        }
    }
}
