using System.Runtime.InteropServices;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegWorker.Handlers;

namespace Beutl.FFmpegWorker.Tests;

// What one computer encodes for a preview, another one decodes.
[TestFixture, NonParallelizable]
public sealed class PreviewDecodingTests
{
    private SharedMemoryBuffer _output = null!;
    private PreviewDecodingHandler _decoder = null!;

    [OneTimeSetUp]
    public void RequireFFmpeg() => FFmpegTestHelpers.RequireFFmpeg();

    [SetUp]
    public void SetUp() => _decoder = new PreviewDecodingHandler();

    [TearDown]
    public void TearDown()
    {
        _decoder.Dispose();
        _output?.Dispose();
    }

    private void Start(bool audio)
    {
        int capacity = PreviewEncodingFormat.DecodedBytes(audio);
        _output = SharedMemoryBuffer.Create($"preview-test-{Guid.NewGuid():N}", capacity);
        _decoder.Start(IpcMessage.Create(1, MessageType.StartPreviewDecoder, new PreviewDecoderStart(_output.Name, capacity, audio)));
    }

    private PreviewDecodedPacket Decode(byte[] packet)
        => _decoder.Decode(IpcMessage.Create(2, MessageType.DecodePreviewPacket, new PreviewDecoderPacket(packet)))
            .RequirePayload<PreviewDecodedPacket>(MessageType.DecodePreviewPacketResult);

    private unsafe T[] Read<T>(int count) where T : unmanaged
    {
        byte* source = _output.AcquirePointer();
        try
        {
            return MemoryMarshal.Cast<byte, T>(new ReadOnlySpan<byte>(source, count * sizeof(T))).ToArray();
        }
        finally
        {
            _output.ReleasePointer();
        }
    }

    private static IEnumerable<byte[]> Encode(int width, int height, bool audio, params byte[][] inputs)
    {
        using var buffer = SharedMemoryBuffer.Create($"preview-test-{Guid.NewGuid():N}", inputs[0].Length);
        using var encoder = new PreviewEncodingHandler();
        encoder.Start(IpcMessage.Create(1, MessageType.StartPreviewEncoder, new PreviewEncoderStart(buffer.Name, inputs[0].Length, width, height, false, audio, false)));
        foreach (byte[] input in inputs)
        {
            buffer.Write(input);
            yield return encoder.Encode(IpcMessage.Create(2, MessageType.EncodePreviewFrame, new PreviewEncoderFrame(input == inputs[0])))
                .RequirePayload<PreviewEncodedPacket>(MessageType.EncodePreviewFrameResult).Data;
        }
    }

    // Two halves of one color each.
    private static byte[] CreatePicture(int width, int height, uint left, uint right)
    {
        uint[] pixels = [.. Enumerable.Range(0, width * height).Select(i => i % width < width / 2 ? left : right)];
        return MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
    }

    [Test]
    public void Every_picture_comes_out_at_once_in_its_colors_and_its_size()
    {
        Start(audio: false);
        (int Width, int Height, uint Left, uint Right)[] pictures =
        [
            (320, 180, 0xffff0000, 0xff0000ff), (320, 180, 0xff00ff00, 0xffffffff), (1920, 1080, 0xff404040, 0xffc08040), (320, 180, 0xff000000, 0xffff00ff),
        ];
        foreach (IGrouping<(int, int), (int Width, int Height, uint Left, uint Right)> stream in new[] { pictures[..2], pictures[2..3], pictures[3..] }
            .SelectMany(part => part.GroupBy(picture => (picture.Width, picture.Height))))
        {
            (int width, int height) = stream.Key;
            byte[][] inputs = [.. stream.Select(picture => CreatePicture(width, height, picture.Left, picture.Right))];
            foreach ((byte[] packet, (int Width, int Height, uint Left, uint Right) picture) in Encode(width, height, audio: false, inputs).Zip(stream))
            {
                Assert.That(Decode(packet), Is.EqualTo(new PreviewDecodedPacket(width, height)));
                uint[] pixels = Read<uint>(width * height);
                AssertColor(pixels[height / 2 * width + width / 4], picture.Left);
                AssertColor(pixels[height / 2 * width + width * 3 / 4], picture.Right);
            }
        }

        static void AssertColor(uint actual, uint expected)
        {
            for (int shift = 0; shift < 32; shift += 8)
                Assert.That((actual >> shift) & 0xff, Is.EqualTo((expected >> shift) & 0xff).Within(8), $"{actual:x8} is not {expected:x8}.");
        }
    }

    // The first packet says how large the picture is, and need not be true.
    [Test]
    public void A_picture_that_is_larger_than_any_preview_is_refused()
    {
        Start(audio: false);
        byte[] packet = Encode(64, 32, audio: false, CreatePicture(64, 32, 0xffffffff, 0xff000000)).Single();
        // The width and the height, in 14 bits each, after the tag and the start code of a key frame.
        (packet[6], packet[7], packet[8], packet[9]) = (0xff, 0x3f, 0xff, 0x3f);
        Assert.That(Decode(packet), Is.EqualTo(new PreviewDecodedPacket()));
        Assert.That(Decode(Encode(64, 32, audio: false, CreatePicture(64, 32, 0xffffffff, 0xff000000)).Single()), Is.EqualTo(new PreviewDecodedPacket(64, 32)));
    }

    [Test]
    public void Sound_comes_out_as_it_went_in()
    {
        const int samples = PreviewEncodingFormat.AudioPacketSamples, packets = 20;
        Start(audio: true);
        // Another tone on each side.
        byte[][] inputs = [.. Enumerable.Range(0, packets).Select(packet => MemoryMarshal.AsBytes(Enumerable.Range(0, samples)
            .SelectMany(i => new[] { Tone(packet * samples + i, 440), Tone(packet * samples + i, 1000) }).ToArray().AsSpan()).ToArray())];
        float[] output = [.. Encode(0, 0, audio: true, inputs).SelectMany(packet =>
        {
            Assert.That(Decode(packet), Is.EqualTo(new PreviewDecodedPacket(Samples: samples)));
            return Read<float>(samples * 2);
        })];
        Assert.That(Strength(output, 0, 440), Is.GreaterThan(10 * Strength(output, 0, 1000)));
        Assert.That(Strength(output, 1, 1000), Is.GreaterThan(10 * Strength(output, 1, 440)));

        static float Tone(int sample, double frequency) => 0.3f * (float)Math.Sin(sample * Math.Tau * frequency / PreviewEncodingFormat.SampleRate);

        static double Strength(float[] interleaved, int channel, double frequency)
        {
            double sine = 0, cosine = 0;
            for (int i = 0; i < interleaved.Length / 2; i++)
            {
                (double s, double c) = Math.SinCos(i * Math.Tau * frequency / PreviewEncodingFormat.SampleRate);
                sine += interleaved[i * 2 + channel] * s;
                cosine += interleaved[i * 2 + channel] * c;
            }

            return Math.Sqrt(sine * sine + cosine * cosine);
        }
    }

    [Test]
    public void Broken_packets_give_nothing_and_the_next_picture_comes()
    {
        Start(audio: false);
        byte[] picture = CreatePicture(64, 32, 0xffffffff, 0xff000000);
        byte[] packet = Encode(64, 32, audio: false, picture).Single();
        Assert.That(Decode([0x11, 0, 0]), Is.EqualTo(new PreviewDecodedPacket()));
        Assert.That(Decode(packet), Is.EqualTo(new PreviewDecodedPacket(64, 32)));
        Assert.That(Decode([]), Is.EqualTo(new PreviewDecodedPacket()));
    }
}
