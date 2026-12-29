using System.Buffers.Binary;
using System.IO.Compression;
using Beutl.Logging;
using Beutl.Media.Mattes;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Beutl.Matting;

// The mattes that one model made for one video, image or project, in one file that only grows: a header, and for each matte its key, the
// length of its data and the data. A file that a crash cut off is read up to there and goes on from there.
//
// It comes with projects that others made, so nothing in it is taken for granted, and a file that is not one of these is never written to.
internal sealed class MatteFile : IDisposable
{
    private const int EntryHeaderSize = 16 + 4;
    private const int Quality = 4;
    private const int Window = 20;
    // More than any model makes.
    private const int MaxSide = 4096;
    // Far more than a matte takes, and little enough to be read without a second thought.
    private const int MaxDataLength = 4 * 1024 * 1024;
    // The frames of nine hours at 60 a second. Entries without data take next to nothing, so a file can have any number of them.
    private const int MaxEntries = 2_000_000;
    // Playback asks for the frames around each frame, so nearly all of them were read for the frame before.
    private const int MaxDecoded = 8;
    private static readonly ILogger s_logger = Log.CreateLogger<MatteFile>();
    private static ReadOnlySpan<byte> Header => "BTMT\u0001\0\0\0"u8;

    private readonly string _path;
    private readonly string? _overflowPath;
    private readonly int _maxEntries;
    private readonly Lock _lock = new();
    private readonly Dictionary<UInt128, (long Offset, int Length)> _entries = [];
    // For this process alone, where neither file can be written.
    private readonly Dictionary<UInt128, byte[]> _unwritten = [];
    private readonly LinkedList<(UInt128 Key, BackgroundMatte Matte)> _decoded = [];
    private MatteFile? _overflow;
    private SafeFileHandle? _handle;
    private bool _isWritable;
    private long _end;

    // What cannot be written to the file, as in a project that is read-only or that another process has open, goes to the other one.
    public MatteFile(string path, string? overflowPath = null, int maxEntries = MaxEntries)
    {
        _maxEntries = maxEntries;
        _path = path;
        _overflowPath = overflowPath;
        lock (_lock)
        {
            if (File.Exists(path))
                Open();
            if (overflowPath != null && File.Exists(overflowPath))
                _overflow = new MatteFile(overflowPath);
        }
    }

    public bool IsEmpty
    {
        get
        {
            lock (_lock)
                return _entries.Count == 0 && _unwritten.Count == 0 && _overflow?.IsEmpty != false;
        }
    }

    // Whether the key is known, and its matte, which is null where there is no such picture, as after the end of a video.
    public bool TryGet(UInt128 key, out BackgroundMatte? matte)
    {
        byte[]? data;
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

            matte = null;
            if (_entries.TryGetValue(key, out (long Offset, int Length) entry))
            {
                data = new byte[entry.Length];
                if (_handle == null)
                    return false;
                if (RandomAccess.Read(_handle, data, entry.Offset) != data.Length)
                {
                    // Something else has cut the file off. What is made from now on goes elsewhere, as nobody knows where the file ends.
                    _entries.Remove(key);
                    _isWritable = false;
                    return false;
                }
            }
            else if (!_unwritten.TryGetValue(key, out data))
            {
                return _overflow?.TryGet(key, out matte) == true;
            }
        }

        if (data.Length == 0)
            return true;

        matte = Decode(data);
        lock (_lock)
        {
            // What is damaged is as if it were not there, and is made again.
            if (matte == null)
            {
                _entries.Remove(key);
                return false;
            }

            _decoded.AddFirst((key, matte));
            if (_decoded.Count > MaxDecoded)
                _decoded.RemoveLast();
            return true;
        }
    }

    public bool Contains(UInt128 key)
    {
        lock (_lock)
            return _entries.ContainsKey(key) || _unwritten.ContainsKey(key) || _overflow?.Contains(key) == true;
    }

    public void Add(UInt128 key, BackgroundMatte? matte)
    {
        byte[] data = matte == null ? [] : Encode(matte);
        lock (_lock)
        {
            if (_entries.ContainsKey(key))
                return;

            if (TryWrite(key, data))
                return;
            if (_overflowPath != null)
                (_overflow ??= new MatteFile(_overflowPath)).Add(key, matte);
            else
                _unwritten[key] = data;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _handle?.Dispose();
            _handle = null;
            _overflow?.Dispose();
        }
    }

    private bool TryWrite(UInt128 key, byte[] data)
    {
        try
        {
            if (_handle == null)
                Open();
            if (_handle == null || !_isWritable)
                return false;

            byte[] entry = new byte[EntryHeaderSize + data.Length];
            BinaryPrimitives.WriteUInt128LittleEndian(entry, key);
            BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(16), data.Length);
            data.CopyTo(entry, EntryHeaderSize);
            RandomAccess.Write(_handle, entry, _end);
            _entries[key] = (_end + EntryHeaderSize, data.Length);
            _end += entry.Length;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not write {File}", _path);
            return false;
        }
    }

    // One process writes. Another one reads what is there, and keeps what it makes itself.
    private void Open()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            // A link would have a file somewhere else written to.
            if (new FileInfo(_path).LinkTarget != null)
                throw new IOException($"{_path} is a link.");

            _handle = File.OpenHandle(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            _isWritable = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _isWritable = false;
            try
            {
                _handle = File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
                s_logger.LogWarning(ex, "Could not open {File}", _path);
                return;
            }
        }

        ReadEntries();
    }

    private void ReadEntries()
    {
        long length = RandomAccess.GetLength(_handle!);
        Span<byte> header = stackalloc byte[EntryHeaderSize];
        if (length == 0)
        {
            _end = Header.Length;
            if (_isWritable)
                RandomAccess.Write(_handle!, Header, 0);
            return;
        }

        if (RandomAccess.Read(_handle!, header[..Header.Length], 0) != Header.Length || !header[..Header.Length].SequenceEqual(Header))
        {
            s_logger.LogWarning("{File} has no mattes in it", _path);
            _isWritable = false;
            return;
        }

        long position = Header.Length;
        int count = 0;
        while (position + EntryHeaderSize <= length && RandomAccess.Read(_handle!, header, position) == EntryHeaderSize)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
            if (size is < 0 or > MaxDataLength || position + EntryHeaderSize + size > length)
                break;

            if (++count > _maxEntries)
            {
                // It is left as it is.
                s_logger.LogWarning("{File} has too many mattes in it", _path);
                _entries.Clear();
                _isWritable = false;
                return;
            }

            _entries[BinaryPrimitives.ReadUInt128LittleEndian(header)] = (position + EntryHeaderSize, size);
            position += EntryHeaderSize + size;
        }

        _end = position;
        if (_isWritable && position < length)
            RandomAccess.SetLength(_handle!, position);
    }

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
