using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Beutl.Matting;

// The frames that have been followed from one anchor, in a file of records by frame: forwards from the anchor the ones after it, and
// backwards the ones before it.
internal sealed class TrackFile : IDisposable
{
    private const int Quality = 4;
    private const int Window = 20;
    private const int FixedLength = sizeof(float) + (ITrackerModel.PointerLength * 2);
    private static ReadOnlySpan<byte> Header => "BTTK\u0001\0\0\0"u8;

    private readonly RecordFile _file;

    public TrackFile(string path, string? overflowPath = null) => _file = new RecordFile(Header, path, overflowPath);

    public bool Contains(int frame) => _file.Contains((UInt128)frame);

    // Whether the subject is there, without reading its mask.
    public bool TryGetPresence(int frame, out bool isThere)
    {
        isThere = false;
        if (!_file.TryRead((UInt128)frame, out byte[] data) || data.Length < FixedLength)
            return false;
        isThere = BinaryPrimitives.ReadSingleLittleEndian(data) > 0;
        return true;
    }

    public bool TryGet(int frame, out TrackEntry? entry)
    {
        entry = null;
        if (!_file.TryRead((UInt128)frame, out byte[] data))
            return false;

        entry = Decode(data);
        // What is damaged is as if it were not there, and is followed again.
        if (entry == null)
            _file.Forget((UInt128)frame);
        return entry != null;
    }

    public void Add(int frame, TrackEntry entry) => _file.Add((UInt128)frame, Encode(entry));

    public void Dispose() => _file.Dispose();

    private static byte[] Encode(TrackEntry entry)
    {
        ReadOnlySpan<byte> mask = MemoryMarshal.AsBytes(entry.Mask.AsSpan());
        // Each row as the difference to the one above, which is nothing for most of a mask.
        var rows = new byte[mask.Length];
        mask[..ITrackerModel.MaskSide].CopyTo(rows);
        for (int i = ITrackerModel.MaskSide; i < rows.Length; i++)
            rows[i] = (byte)(mask[i] - mask[i - ITrackerModel.MaskSide]);

        var data = new byte[FixedLength + BrotliEncoder.GetMaxCompressedLength(rows.Length)];
        BinaryPrimitives.WriteSingleLittleEndian(data, entry.Presence);
        for (int i = 0; i < ITrackerModel.PointerLength; i++)
            BinaryPrimitives.WriteHalfLittleEndian(data.AsSpan(sizeof(float) + (i * 2)), entry.Pointer[i]);
        if (!BrotliEncoder.TryCompress(rows, data.AsSpan(FixedLength), out int written, Quality, Window))
            throw new InvalidOperationException("A mask could not be compressed.");
        return data[..(FixedLength + written)];
    }

    private static TrackEntry? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < FixedLength)
            return null;

        float presence = BinaryPrimitives.ReadSingleLittleEndian(data);
        var pointer = new Half[ITrackerModel.PointerLength];
        for (int i = 0; i < pointer.Length; i++)
        {
            pointer[i] = BinaryPrimitives.ReadHalfLittleEndian(data[(sizeof(float) + (i * 2))..]);
            if (!Half.IsFinite(pointer[i]))
                return null;
        }

        var rows = new byte[ITrackerModel.MaskLength];
        if (!float.IsFinite(presence)
            || !BrotliDecoder.TryDecompress(data[FixedLength..], rows, out int written) || written != rows.Length)
        {
            return null;
        }

        for (int i = ITrackerModel.MaskSide; i < rows.Length; i++)
            rows[i] += rows[i - ITrackerModel.MaskSide];
        return new TrackEntry(presence, pointer, MemoryMarshal.Cast<byte, sbyte>(rows).ToArray());
    }
}
