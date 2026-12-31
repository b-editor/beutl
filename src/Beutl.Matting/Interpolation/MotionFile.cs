using System.Buffers.Binary;
using System.IO.Compression;

namespace Beutl.Matting.Interpolation;

// The motion that one model found in one video, in a file of records by the key of the moment that it leads to.
internal sealed class MotionFile(string path, string? overflowPath = null) : IDisposable
{
    private const int Quality = 4;
    private const int Window = 20;
    private const int MaxSide = 4096;
    // The preview draws the same moment several times while an element is edited.
    private const int MaxDecoded = 4;
    private static ReadOnlySpan<byte> Header => "BTMO\u0001\0\0\0"u8;

    private readonly RecordFile _file = new(Header, path, overflowPath);
    private readonly Lock _lock = new();
    private readonly LinkedList<(int Key, FrameMotion Motion)> _decoded = [];

    public bool Contains(int key) => _file.Contains((UInt128)key);

    // Whether the moment is known, and the motion towards it, which is null where nothing moves: the two frames are the same, the scene
    // changes between them, or there is no second one.
    public bool TryGet(int key, out FrameMotion? motion)
    {
        lock (_lock)
        {
            foreach ((int known, FrameMotion decoded) in _decoded)
            {
                if (known != key)
                    continue;
                motion = decoded;
                return true;
            }
        }

        motion = null;
        if (!_file.TryRead((UInt128)key, out byte[] data))
            return false;
        if (data.Length == 0)
            return true;

        motion = Decode(data);
        // What is damaged is as if it were not there, and is made again.
        if (motion == null)
        {
            _file.Forget((UInt128)key);
            return false;
        }

        lock (_lock)
        {
            _decoded.AddFirst((key, motion));
            if (_decoded.Count > MaxDecoded)
                _decoded.RemoveLast();
        }

        return true;
    }

    public void Add(int key, FrameMotion? motion) => _file.Add((UInt128)key, motion == null ? [] : Encode(motion));

    public void Dispose() => _file.Dispose();

    private static byte[] Encode(FrameMotion motion)
    {
        // Each row as the difference to the one above, which is little for most of a picture, and the two bytes of a number apart.
        int cells = motion.Flow.Length;
        var rows = new byte[(cells * 2) + motion.Mask.Length];
        int columns = motion.Columns, plane = columns * motion.Rows;
        for (int i = 0; i < cells; i++)
        {
            var difference = (ushort)(motion.Flow[i] - (i % plane < columns ? 0 : motion.Flow[i - columns]));
            rows[i] = (byte)difference;
            rows[cells + i] = (byte)(difference >> 8);
        }

        Span<byte> mask = rows.AsSpan(cells * 2);
        for (int i = 0; i < mask.Length; i++)
            mask[i] = (byte)(motion.Mask[i] - (i < motion.MaskColumns ? 0 : motion.Mask[i - motion.MaskColumns]));

        var data = new byte[4 + BrotliEncoder.GetMaxCompressedLength(rows.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(data, (ushort)motion.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), (ushort)motion.Height);
        if (!BrotliEncoder.TryCompress(rows, data.AsSpan(4), out int written, Quality, Window))
            throw new InvalidOperationException("The motion could not be compressed.");
        return data[..(4 + written)];
    }

    private static FrameMotion? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4)
            return null;

        int width = BinaryPrimitives.ReadUInt16LittleEndian(data);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        if (width is 0 or > MaxSide || height is 0 or > MaxSide)
            return null;

        int columns = FrameMotion.GetCells(width, FrameMotion.FlowStep);
        int plane = columns * FrameMotion.GetCells(height, FrameMotion.FlowStep);
        int maskColumns = FrameMotion.GetCells(width, FrameMotion.MaskStep);
        var flow = new short[plane * 4];
        var mask = new byte[maskColumns * FrameMotion.GetCells(height, FrameMotion.MaskStep)];
        var rows = new byte[(flow.Length * 2) + mask.Length];
        if (!BrotliDecoder.TryDecompress(data[4..], rows, out int written) || written != rows.Length)
            return null;

        for (int i = 0; i < flow.Length; i++)
        {
            int difference = rows[i] | (rows[flow.Length + i] << 8);
            flow[i] = (short)(difference + (i % plane < columns ? 0 : flow[i - columns]));
        }

        rows.AsSpan(flow.Length * 2).CopyTo(mask);
        for (int i = maskColumns; i < mask.Length; i++)
            mask[i] += mask[i - maskColumns];
        return new FrameMotion(width, height, flow, mask);
    }
}
