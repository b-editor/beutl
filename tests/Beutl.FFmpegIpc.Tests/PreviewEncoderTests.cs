using Beutl.Extensions.FFmpeg;

namespace Beutl.FFmpegIpc.Tests;

[TestFixture, NonParallelizable]
public class PreviewEncoderTests
{
    [Test]
    public async Task The_pixels_may_change_once_an_encode_has_begun()
    {
        DecodingWorkerTestHelpers.RequireDecodingWorker();
        const int width = 640, height = 360;
        byte[] pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)200);
        using var encoder = new PreviewEncoder(width, height, hdr: false);

        Task<byte[]> flat = await encoder.BeginEncodeAsync(pixels, keyFrame: true, CancellationToken.None);
        new Random(1).NextBytes(pixels);
        int flatSize = (await flat).Length;
        int noiseSize = (await encoder.EncodeAsync(pixels, keyFrame: true, CancellationToken.None)).Length;

        Assert.That(flatSize, Is.Positive.And.LessThan(noiseSize / 10));
    }
}
