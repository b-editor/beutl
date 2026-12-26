using Beutl.Audio;
using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.Media.Decoding;

namespace Beutl.FFmpegIpc.Tests;

// The real worker gives the size of its audio buffer when it opens a file (#5806), and the host then maps the whole buffer on its first
// read and removes its name. A read that needs more of the buffer than the first one did has to find it mapped.
[TestFixture, NonParallelizable]
public class FFmpegReaderProxyAudioBufferTests
{
    private const int SampleRate = 8000;

    [Test]
    public void A_longer_read_after_a_shorter_one_finds_the_buffer_mapped()
    {
        DecodingWorkerTestHelpers.RequireDecodingWorker();
        string path = Path.Combine(Path.GetTempPath(), $"beutl-audio-buffer-{Guid.NewGuid():N}.wav");
        TestWav.WriteSinePcmWav(path, SampleRate, SampleRate * 2);
        try
        {
            var decoderInfo = new FFmpegDecoderInfo(new FFmpegDecodingSettings());
            using MediaReader reader = decoderInfo.Open(path, new MediaOptions(MediaMode.Audio))
                ?? throw new AssertionException("The worker did not open the file.");

            // 100 samples fill a small part of the buffer; the next read, one second, fills all of it.
            Assert.That(reader.ReadAudio(0, 100, out AudioBuffer? small), Is.True);
            using (small)
                AssertTone(small!, 0, 100);
            Assert.That(reader.ReadAudio(100, SampleRate, out AudioBuffer? large), Is.True);
            using (large)
                AssertTone(large!, 100, SampleRate);

            // Longer than a second, so that the reader asks for it in chunks.
            Assert.That(reader.ReadAudio(0, SampleRate + 500, out AudioBuffer? chunked), Is.True);
            using (chunked)
                AssertTone(chunked!, 0, SampleRate + 500);
        }
        finally
        {
            TestFolders.DeleteFile(path);
        }
    }

    private static void AssertTone(AudioBuffer audio, int start, int count)
    {
        Assert.That(audio.SampleCount, Is.EqualTo(count));
        Assert.That(audio.ChannelCount, Is.EqualTo(1));
        float[] samples = audio.GetChannelData(0).ToArray();
        for (int i = 0; i < count; i += 97)
            Assert.That(
                samples[i],
                Is.EqualTo(TestWav.SineSample(start + i, SampleRate)).Within(1e-4f),
                $"sample {start + i}"
            );
    }
}
