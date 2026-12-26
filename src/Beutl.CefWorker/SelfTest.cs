using System.IO.Compression;
using System.Text;
using Beutl.CefWorker.Hosting;

namespace Beutl.CefWorker;

/// <summary>
/// A development aid: <c>--self-test &lt;page folder&gt;</c> draws the page at a few times and writes PNG files next to it.
/// </summary>
internal static class SelfTest
{
    public static async Task<int> RunAsync(string spec)
    {
        string folder = spec;
        int width = 640,
            height = 360;
        float scale = 1f;
        bool shared = false;
        double[] times = [0, 0.5, 1];
        string output = Path.Combine(Path.GetTempPath(), "beutl-cef-selftest");
        foreach (string part in Environment.GetEnvironmentVariable("BEUTL_CEF_SELFTEST")?.Split(';') ?? [])
        {
            string[] kv = part.Split('=', 2);
            if (kv.Length != 2)
            {
                continue;
            }

            switch (kv[0])
            {
                case "w":
                    width = int.Parse(kv[1]);
                    break;
                case "h":
                    height = int.Parse(kv[1]);
                    break;
                case "scale":
                    scale = float.Parse(kv[1], System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "shared":
                    shared = kv[1] == "1";
                    break;
                case "times":
                    times =
                    [
                        .. kv[1]
                            .Split(',')
                            .Select(x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)),
                    ];
                    break;
                case "out":
                    output = kv[1];
                    break;
            }
        }

        Directory.CreateDirectory(output);
        var session = new PageSession(
            new PageOptions(
                folder,
                "index.html",
                width,
                height,
                scale,
                "{}",
                TimeSpan.FromSeconds(20),
                TimeSpan.FromSeconds(30),
                shared
            )
        );
        PageInfo info = await session.OpenAsync(CancellationToken.None);
        WorkerLog.Information(
            $"opened: contract={info.HasFrameContract} duration={info.Duration} load={info.LoadMilliseconds:0}ms warnings=[{string.Join("; ", info.Warnings)}] textures={info.SharedTextureKind ?? "none"}"
        );
        int pixelWidth = session.PixelWidth,
            pixelHeight = session.PixelHeight;
        byte[] buffer = new byte[pixelWidth * pixelHeight * 4];
        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            foreach (double t in times)
            {
                PageFrameResult frame = await session.RenderAsync(
                    t,
                    "{}",
                    pin.AddrOfPinnedObject(),
                    buffer.Length,
                    CancellationToken.None
                );
                if (frame.SharedTexture is { } texture)
                {
                    // The pixels are on the GPU: the host reads them; here the frame is only reported.
                    WorkerLog.Information(
                        $"t={t}: a texture, handle 0x{texture.Handle:x}, {texture.Width}x{texture.Height}, paint={frame.PaintMilliseconds:0.0}ms"
                    );
                    continue;
                }

                string path = Path.Combine(output, $"frame-{t:0.###}.png");
                WritePng(path, buffer, frame.PixelWidth, frame.PixelHeight);
                int alpha0 = 0;
                for (int i = 3; i < buffer.Length; i += 4)
                {
                    if (buffer[i] == 0)
                        alpha0++;
                }

                WorkerLog.Information(
                    $"t={t}: {frame.PixelWidth}x{frame.PixelHeight} seek={frame.SeekMilliseconds:0.0}ms paint={frame.PaintMilliseconds:0.0}ms transparent={alpha0 * 100.0 / (buffer.Length / 4):0.0}% warnings=[{string.Join("; ", frame.Warnings)}] -> {path}"
                );
            }
        }
        finally
        {
            pin.Free();
        }

        await session.CloseAsync();
        return 0;
    }

    // BGRA premultiplied (as CEF paints) to an unpremultiplied RGBA PNG, for looking at.
    private static void WritePng(string path, byte[] bgra, int width, int height)
    {
        using var stream = File.Create(path);
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> header = stackalloc byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = 6;
        WriteChunk(stream, "IHDR", header);
        byte[] raw = new byte[(width * 4 + 1) * height];
        for (int y = 0; y < height; y++)
        {
            int row = y * (width * 4 + 1);
            raw[row] = 0;
            for (int x = 0; x < width; x++)
            {
                int s = (y * width + x) * 4,
                    d = row + 1 + x * 4;
                byte a = bgra[s + 3];
                raw[d] = Un(bgra[s + 2], a);
                raw[d + 1] = Un(bgra[s + 1], a);
                raw[d + 2] = Un(bgra[s], a);
                raw[d + 3] = a;
            }
        }

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            z.Write(raw);
        }

        WriteChunk(stream, "IDAT", compressed.ToArray());
        WriteChunk(stream, "IEND", []);
    }

    private static byte Un(byte c, byte a) => a == 0 ? (byte)0 : (byte)Math.Min(255, c * 255 / a);

    private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        byte[] name = Encoding.ASCII.GetBytes(type);
        stream.Write(name);
        stream.Write(data);
        uint crc = Crc32(name, data);
        Span<byte> crcBytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint Crc32(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte x in a)
            crc = Step(crc, x);
        foreach (byte x in b)
            crc = Step(crc, x);
        return ~crc;
    }

    private static uint Step(uint crc, byte value)
    {
        crc ^= value;
        for (int k = 0; k < 8; k++)
        {
            crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }

        return crc;
    }
}
