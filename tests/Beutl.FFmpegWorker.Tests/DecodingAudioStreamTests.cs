using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegWorker.Handlers;
using Beutl.Media.Decoding;

namespace Beutl.FFmpegWorker.Tests;

[TestFixture, NonParallelizable]
public sealed class DecodingAudioStreamTests
{
    [OneTimeSetUp]
    public void OneTimeSetUp() => FFmpegTestHelpers.RequireFFmpeg();

    [Test]
    public void Opening_AFileWithASoundStreamNoDecoderKnows_ReportsTheSoundStreamButNotSound()
    {
        string path = WriteUnknownSoundMp4();
        try
        {
            using var handler = new DecodingHandler();
            OpenFileResponse both = Open(handler, path, MediaMode.AudioVideo);
            Assert.Multiple(() =>
            {
                Assert.That(both.HasVideo, Is.True);
                Assert.That(both.HasAudio, Is.False);
                Assert.That(both.HasAudioStream, Is.True, "the sound stream is in the file, though no decoder opened it");
            });

            OpenFileResponse audio = Open(handler, path, MediaMode.Audio);
            Assert.That((audio.HasAudio, audio.HasAudioStream), Is.EqualTo((false, true)));

            OpenFileResponse video = Open(handler, path, MediaMode.Video);
            Assert.That((video.HasVideo, video.HasAudio, video.HasAudioStream), Is.EqualTo((true, false, false)),
                "Asked for the picture alone, FFmpeg reports nothing of the sound.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static OpenFileResponse Open(DecodingHandler handler, string path, MediaMode mode)
        => handler.HandleOpen(IpcMessage.Create(1, MessageType.OpenFile, new OpenFileRequest
        {
            FilePath = path,
            StreamsToLoad = (int)mode,
        })).GetPayload<OpenFileResponse>()!;

    internal static string WriteUnknownSoundMp4()
    {
        string source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "deinterlace-tff.mp4");
        byte[] bytes = File.ReadAllBytes(source);
        // The DecoderConfigDescriptor of the AAC track names its object type. An unknown one leaves the sound track
        // in the file without a decoder.
        byte[] descriptor = [0x04, 0x80, 0x80, 0x80, 0x17, 0x40];
        int at = bytes.AsSpan().IndexOf(descriptor);
        Assert.That(at, Is.GreaterThanOrEqualTo(0), "The fixture must have an AAC audio track.");
        bytes[at + descriptor.Length - 1] = 0x01;
        string path = Path.Combine(Path.GetTempPath(), $"beutl-unknown-sound-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
