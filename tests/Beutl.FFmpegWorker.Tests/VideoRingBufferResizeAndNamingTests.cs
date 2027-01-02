using System.Text.RegularExpressions;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegWorker.Decoding;
using Beutl.FFmpegWorker.Handlers;
using Beutl.Media.Decoding;
using static Beutl.FFmpegIpc.Tests.TestWav;

namespace Beutl.FFmpegWorker.Tests;

[TestFixture, NonParallelizable]
public sealed partial class VideoRingBufferResizeAndNamingTests
{
    private static string VideoFixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "mf-unsupported.flv");

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        FFmpegTestHelpers.RequireFFmpeg();
    }

    [Test]
    public unsafe void ResizeAllocationFailure_PreservesExistingBufferAndAllowsLaterResize()
    {
        const int slotCount = 4;
        const long tinySlotSize = 16;

        using var reader = new FFmpegReader(VideoFixturePath, new MediaOptions(MediaMode.Video), new FFmpegDecodingSettings());
        using var gate = new SemaphoreSlim(1, 1);
        var initialBuffer = SharedMemoryBuffer.Create($"beutl-ring-resize-fail-{Guid.NewGuid():N}", tinySlotSize * slotCount);
        byte[] sentinel = [1, 2, 3, 4, 5, 6, 7, 8];
        initialBuffer.Write(sentinel);

        int gen = 0;
        using var ring = new VideoRingBuffer(
            slotCount, tinySlotSize, initialBuffer, reader, readerId: 7, gate, () => Interlocked.Increment(ref gen))
        {
            CreateSharedMemoryForTest = (_, _) => throw new IOException("Simulated shared memory allocation failure."),
        };

        Assert.That(() => ring.ReadFrame(0), Throws.TypeOf<IOException>());

        // The original buffer must still be live and intact because the resize failed before swap.
        Assert.That(ring.VideoBuffer, Is.SameAs(initialBuffer));
        byte[] readBack = new byte[sentinel.Length];
        initialBuffer.Read(readBack);
        Assert.That(readBack, Is.EqualTo(sentinel));

        // Once allocation succeeds, a subsequent read resizes cleanly and emits a random buffer name.
        ring.CreateSharedMemoryForTest = null;
        RingBufferReadResult result = ring.ReadFrame(0);
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True);
            Assert.That(ring.VideoBuffer, Is.Not.SameAs(initialBuffer));
            Assert.That(result.NewSharedMemoryName, Is.Not.Null);
            Assert.That(VideoResizeShmNamePattern().IsMatch(result.NewSharedMemoryName!), Is.True,
                $"expected random hex suffix in '{result.NewSharedMemoryName}'");
            Assert.That(result.NewSlotSize, Is.GreaterThan(tinySlotSize));
            Assert.That(result.NewSlotCount, Is.EqualTo(slotCount));
        });
    }

    [Test]
    public void DecodingHandler_Open_GeneratesRandomSharedMemoryNames()
    {
        string wavPath = Path.Combine(Path.GetTempPath(), $"beutl-shm-naming-{Guid.NewGuid():N}.wav");
        WriteSilentPcmWav(wavPath);
        try
        {
            using var handler = new DecodingHandler();
            OpenFileResponse video1 = Open(handler, VideoFixturePath, MediaMode.Video);
            OpenFileResponse video2 = Open(handler, VideoFixturePath, MediaMode.Video);
            OpenFileResponse audio = Open(handler, wavPath, MediaMode.Audio);

            Assert.Multiple(() =>
            {
                Assert.That(video1.VideoSharedMemoryName, Is.Not.Null);
                Assert.That(video2.VideoSharedMemoryName, Is.Not.Null);
                Assert.That(audio.AudioSharedMemoryName, Is.Not.Null);
                Assert.That(VideoOpenShmNamePattern().IsMatch(video1.VideoSharedMemoryName!), Is.True,
                    $"expected random hex suffix in '{video1.VideoSharedMemoryName}'");
                Assert.That(VideoOpenShmNamePattern().IsMatch(video2.VideoSharedMemoryName!), Is.True,
                    $"expected random hex suffix in '{video2.VideoSharedMemoryName}'");
                Assert.That(AudioOpenShmNamePattern().IsMatch(audio.AudioSharedMemoryName!), Is.True,
                    $"expected random hex suffix in '{audio.AudioSharedMemoryName}'");
                Assert.That(video1.VideoSharedMemoryName, Is.Not.EqualTo(video2.VideoSharedMemoryName));
            });
        }
        finally
        {
            File.Delete(wavPath);
        }
    }

    private static OpenFileResponse Open(DecodingHandler handler, string path, MediaMode mode)
    {
        IpcMessage response = handler.HandleOpen(IpcMessage.Create(
            1, MessageType.OpenFile, new OpenFileRequest { FilePath = path, StreamsToLoad = (int)mode }));
        return response.GetPayload<OpenFileResponse>()!;
    }

    [GeneratedRegex(@"^beutl-ffmpeg-video-\d+-\d+-[0-9a-f]{32}$")]
    private static partial Regex VideoOpenShmNamePattern();

    [GeneratedRegex(@"^beutl-ffmpeg-audio-\d+-\d+-[0-9a-f]{32}$")]
    private static partial Regex AudioOpenShmNamePattern();

    [GeneratedRegex(@"^beutl-ffmpeg-video-\d+-\d+-\d+-[0-9a-f]{32}$")]
    private static partial Regex VideoResizeShmNamePattern();
}
