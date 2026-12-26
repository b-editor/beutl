using Beutl.Extensions.FFmpeg;

namespace Beutl.FFmpegIpc.Tests;

// The preview encoder's buffer is the host's, and the worker opens it (#5806): once it has, nothing needs the name any more, and
// an editor that crashes while it streams a preview leaves no file behind.
[TestFixture, NonParallelizable]
[Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
public class PreviewEncoderSharedMemoryTests
{
    [Test]
    public async Task The_host_removes_the_name_of_its_buffer_once_the_worker_has_opened_it()
    {
        DecodingWorkerTestHelpers.RequireDecodingWorker();
        const int width = 64,
            height = 32;
        byte[] pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)200);
        using var encoder = new PreviewEncoder(width, height, hdr: false);
        string name = encoder.BufferName;
        Assert.That(SharedMemoryBackingTests.NameExists(name), Is.True, "the worker opens the buffer by its name");

        byte[] first = await encoder.EncodeAsync(pixels, keyFrame: true, CancellationToken.None);

        Assert.That(first, Is.Not.Empty);
        Assert.That(
            SharedMemoryBackingTests.NameExists(name),
            Is.False,
            "the worker has the buffer, and the name is of no use"
        );
        // The frames go on through the mappings.
        Array.Fill(pixels, (byte)30);
        byte[] second = await encoder.EncodeAsync(pixels, keyFrame: false, CancellationToken.None);
        Assert.That(second, Is.Not.Empty);
    }
}
