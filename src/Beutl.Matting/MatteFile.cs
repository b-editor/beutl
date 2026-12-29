using System.Buffers.Binary;
using System.IO.Compression;
using Beutl.Media.Mattes;

namespace Beutl.Matting;

// The mattes that one model made for one video, image or project, in a file of records by frame or by what the picture shows.
internal sealed class MatteFile : IDisposable
{
    private const int Quality = 4;
    private const int Window = 20;
    // More than any model makes.
    private const int MaxSide = 4096;
    // Playback asks for the frames around each frame, so nearly all of them were read for the frame before.
    private const int MaxDecoded = 8;
    private static ReadOnlySpan<byte> Header => "BTMT\u0001\0\0\0"u8;

    private readonly RecordFile _file;
    private readonly Lock _lock = new();
    private readonly LinkedList<(UInt128 Key, BackgroundMatte Matte)> _decoded = [];

    public MatteFile(string path, string? overflowPath = null, int maxEntries = 2_000_000)
        => _file = new RecordFile(Header, path, overflowPath, maxEntries);

    public bool IsEmpty => _file.IsEmpty;

    // Whether the key is known, and its matte, which is null where there is no such picture, as after the end of a video.
    public bool TryGet(UInt128 key, out BackgroundMatte? matte)
    {
        lock (_lock)
        {
            for (LinkedListNode<(UInt128 Key, BackgroundMatte Matte)>? node = _decoded.First; node != null; node = node.Next)
            {
                if (node.Value.Key != key)
                    continue;
                _decoded.Remove(node);
                _decoded.AddFirst(node);
                matte = node.Value.Matte;
                return true;
            }
        }

        matte = null;
        if (!_file.TryRead(key, out byte[] data))
            return false;
        if (data.Length == 0)
            return true;

        matte = Decode(data);
        // What is damaged is as if it were not there, and is made again.
        if (matte == null)
        {
            _file.Forget(key);
            return false;
        }

        lock (_lock)
        {
            _decoded.AddFirst((key, matte));
            if (_decoded.Count > MaxDecoded)
                _decoded.RemoveLast();
        }

        return true;
    }

    public bool Contains(UInt128 key) => _file.Contains(key);

    public void Add(UInt128 key, BackgroundMatte? matte) => _file.Add(key, matte == null ? [] : Encode(matte));

    public void Dispose() => _file.Dispose();

    private static byte[] Encode(BackgroundMatte matte)
    {
        ReadOnlySpan<byte> values = matte.Values;
        // Each row as the difference to the one above, which is nothing for most of a matte.
        var rows = new byte[values.Length];
        values[..matte.Width].CopyTo(rows);
        for (int i = matte.Width; i < rows.Length; i++)
            rows[i] = (byte)(values[i] - values[i - matte.Width]);

        var data = new byte[4 + BrotliEncoder.GetMaxCompressedLength(rows.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(data, (ushort)matte.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), (ushort)matte.Height);
        if (!BrotliEncoder.TryCompress(rows, data.AsSpan(4), out int written, Quality, Window))
            throw new InvalidOperationException("A matte could not be compressed.");
        return data[..(4 + written)];
    }

    private static BackgroundMatte? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4)
            return null;

        int width = BinaryPrimitives.ReadUInt16LittleEndian(data);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        if (width is 0 or > MaxSide || height is 0 or > MaxSide)
            return null;

        var values = new byte[width * height];
        if (!BrotliDecoder.TryDecompress(data[4..], values, out int written) || written != values.Length)
            return null;

        for (int i = width; i < values.Length; i++)
            values[i] += values[i - width];
        return new BackgroundMatte(width, height, values);
    }
}
