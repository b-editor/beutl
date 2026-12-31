using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.Transport;
using Beutl.Media.Decoding;

namespace Beutl.FFmpegIpc.Tests;

[TestFixture, NonParallelizable]
public sealed class FFmpegReaderUnknownAudioContractTests
{
    private string _path = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        string source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "deinterlace-tff.mp4");
        byte[] bytes = File.ReadAllBytes(source);
        // The DecoderConfigDescriptor of the AAC track names its object type. An unknown one leaves the sound track
        // in the file without a decoder.
        byte[] descriptor = [0x04, 0x80, 0x80, 0x80, 0x17, 0x40];
        int at = bytes.AsSpan().IndexOf(descriptor);
        Assert.That(at, Is.GreaterThanOrEqualTo(0), "The fixture must have an AAC audio track.");
        bytes[at + descriptor.Length - 1] = 0x01;
        _path = Path.Combine(Path.GetTempPath(), $"beutl-unknown-sound-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(_path, bytes);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_path is null) return;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(_path)) File.Delete(_path);
                return;
            }
            catch (IOException) when (attempt < 19)
            {
                // The FFmpeg worker may still be releasing the file handle.
                await Task.Delay(50);
            }
        }
    }

    [Test]
    public async Task OpenFile_WithAnUnknownSoundCodec_ReportsTheSoundStreamAndNotTheSound()
    {
        IpcConnection connection = DecodingWorkerTestHelpers.RequireDecodingWorker();
        var responses = new List<OpenFileResponse>();
        try
        {
            OpenFileResponse both = Open(connection, MediaMode.AudioVideo);
            responses.Add(both);
            Assert.Multiple(() =>
            {
                Assert.That(both.HasVideo, Is.True);
                Assert.That(both.HasAudio, Is.False);
                Assert.That(both.HasAudioStream, Is.True, "the worker reports the sound stream it could not decode");
            });

            OpenFileResponse audio = Open(connection, MediaMode.Audio);
            responses.Add(audio);
            Assert.That((audio.HasAudio, audio.HasAudioStream), Is.EqualTo((false, true)));

            OpenFileResponse video = Open(connection, MediaMode.Video);
            responses.Add(video);
            Assert.That((video.HasVideo, video.HasAudio, video.HasAudioStream), Is.EqualTo((true, false, false)),
                "Asked for the picture alone, the worker reports nothing of the sound.");
        }
        finally
        {
            foreach (OpenFileResponse response in responses)
                await FFmpegWorkerRequests.CloseReader(connection, response.ReaderId, FFmpegWorkerRequests.DefaultTimeout);
        }
    }

    [Test]
    public void FFmpegDecoderInfo_WithAnUnknownSoundCodec_ReturnsAReaderThatKnowsTheSoundStreamExists()
    {
        DecodingWorkerTestHelpers.RequireDecodingWorker();
        var decoder = new FFmpegDecoderInfo(new FFmpegDecodingSettings());

        using FFmpegReaderProxy? both = decoder.Open(_path, new MediaOptions(MediaMode.AudioVideo)) as FFmpegReaderProxy;
        Assert.That(both, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(both!.HasVideo, Is.True);
            Assert.That(both.HasAudio, Is.False);
            Assert.That(both.HasAudioStream, Is.True, "the proxy carries the sound stream the worker found");
        });

        using FFmpegReaderProxy? video = decoder.Open(_path, new MediaOptions(MediaMode.Video)) as FFmpegReaderProxy;
        Assert.That(video, Is.Not.Null);
        Assert.That((video!.HasVideo, video.HasAudio, video.HasAudioStream), Is.EqualTo((true, false, false)),
            "Asked for the picture alone, the proxy reports nothing of the sound.");
    }

    private OpenFileResponse Open(IpcConnection connection, MediaMode mode)
        => connection.RequestAsync<OpenFileRequest, OpenFileResponse>(
            MessageType.OpenFile, MessageType.OpenFileResult, new OpenFileRequest
            {
                FilePath = _path,
                StreamsToLoad = (int)mode,
            }).GetAwaiter().GetResult();
}
