using System.Buffers.Binary;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Beutl.Matting;

// Records by key in one file that only grows: a header, and for each record its key, the length of its data and the data. A file that a
// crash cut off is read up to there and goes on from there.
//
// It comes with projects that others made, so nothing in it is taken for granted, and a file that is not one of these is never written to.
internal sealed class RecordFile : IDisposable
{
    private const int RecordHeaderSize = 16 + 4;
    // Far more than a matte takes, and little enough to be read without a second thought.
    private const int MaxDataLength = 4 * 1024 * 1024;
    // The frames of nine hours at 60 a second. Records without data take next to nothing, so a file can have any number of them.
    private const int MaxEntries = 2_000_000;
    private static readonly ILogger s_logger = Log.CreateLogger<RecordFile>();

    private readonly byte[] _header;
    private readonly string _path;
    private readonly string? _overflowPath;
    private readonly int _maxEntries;
    private readonly Lock _lock = new();
    private readonly Dictionary<UInt128, (long Offset, int Length)> _entries = [];
    // For this process alone, where neither file can be written.
    private readonly Dictionary<UInt128, byte[]> _unwritten = [];
    private RecordFile? _overflow;
    private SafeFileHandle? _handle;
    private bool _isWritable;
    private long _end;

    // What cannot be written to the file, as in a project that is read-only or that another process has open, goes to the other one.
    public RecordFile(ReadOnlySpan<byte> header, string path, string? overflowPath = null, int maxEntries = MaxEntries)
    {
        _header = header.ToArray();
        _maxEntries = maxEntries;
        _path = path;
        _overflowPath = overflowPath;
        lock (_lock)
        {
            if (File.Exists(path))
                Open();
            if (overflowPath != null && File.Exists(overflowPath))
                _overflow = new RecordFile(_header, overflowPath);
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

    public bool Contains(UInt128 key)
    {
        lock (_lock)
            return _entries.ContainsKey(key) || _unwritten.ContainsKey(key) || _overflow?.Contains(key) == true;
    }

    public bool TryRead(UInt128 key, out byte[] data)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out (long Offset, int Length) entry))
            {
                data = new byte[entry.Length];
                if (_handle == null)
                    return false;
                if (RandomAccess.Read(_handle, data, entry.Offset) == data.Length)
                    return true;

                // Something else has cut the file off. What is made from now on goes elsewhere, as nobody knows where the file ends.
                _entries.Remove(key);
                _isWritable = false;
                return false;
            }

            if (_unwritten.TryGetValue(key, out byte[]? held))
            {
                data = held;
                return true;
            }

            data = [];
            return _overflow?.TryRead(key, out data) == true;
        }
    }

    // A key that is there already keeps its record.
    public void Add(UInt128 key, byte[] data)
    {
        lock (_lock)
        {
            if (_entries.ContainsKey(key))
                return;

            if (TryWrite(key, data))
                return;
            if (_overflowPath != null)
                (_overflow ??= new RecordFile(_header, _overflowPath)).Add(key, data);
            else
                _unwritten[key] = data;
        }
    }

    // Forgets a record that turned out to be damaged, so that it is made again. The file keeps it, and the one made next comes after it.
    public void Forget(UInt128 key)
    {
        lock (_lock)
        {
            _entries.Remove(key);
            _unwritten.Remove(key);
            _overflow?.Forget(key);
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

            byte[] record = new byte[RecordHeaderSize + data.Length];
            BinaryPrimitives.WriteUInt128LittleEndian(record, key);
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(16), data.Length);
            data.CopyTo(record, RecordHeaderSize);
            RandomAccess.Write(_handle, record, _end);
            _entries[key] = (_end + RecordHeaderSize, data.Length);
            _end += record.Length;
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
        Span<byte> header = stackalloc byte[RecordHeaderSize];
        if (length == 0)
        {
            _end = _header.Length;
            if (_isWritable)
                RandomAccess.Write(_handle!, _header, 0);
            return;
        }

        if (RandomAccess.Read(_handle!, header[.._header.Length], 0) != _header.Length || !header[.._header.Length].SequenceEqual(_header))
        {
            s_logger.LogWarning("{File} is not what it is named for", _path);
            _isWritable = false;
            return;
        }

        long position = _header.Length;
        int count = 0;
        while (position + RecordHeaderSize <= length && RandomAccess.Read(_handle!, header, position) == RecordHeaderSize)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
            if (size is < 0 or > MaxDataLength || position + RecordHeaderSize + size > length)
                break;

            if (++count > _maxEntries)
            {
                // It is left as it is.
                s_logger.LogWarning("{File} has too many records in it", _path);
                _entries.Clear();
                _isWritable = false;
                return;
            }

            _entries[BinaryPrimitives.ReadUInt128LittleEndian(header)] = (position + RecordHeaderSize, size);
            position += RecordHeaderSize + size;
        }

        _end = position;
        if (_isWritable && position < length)
            RandomAccess.SetLength(_handle!, position);
    }
}
