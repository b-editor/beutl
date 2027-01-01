using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;

using Beutl.Media;

namespace Beutl.Models;

// Written into the files of the frame store, so a value keeps its meaning.
internal enum CacheFormat
{
    Bgra8888,
    I420,
    LinearRgbaF16
}

// A frame as the frame cache and the files of the frame store hold it. What holds it beside its maker takes a reference of its own.
// The memory is not from the GC or a pool: the sizes differ from frame to frame, and a pool rounds each up to a power of two.
internal sealed unsafe class CachePayload
{
    // The parts of a frame that are compressed by themselves, so that several cores can read one frame.
    public const int StripCount = 4;
    // Below this, what starting the threads takes is more than the memory is worth.
    private const int MinCompressedLength = 64 * 1024;
    private const int Quality = 1;
    private static readonly ParallelOptions s_parallel = new() { MaxDegreeOfParallelism = StripCount };

    private byte* _data;
    private int _refCount = 1;

    // stripLengths tells how long each compressed strip is. Null when the pixels are there as they are.
    public CachePayload(int dataLength, int width, int height, CacheFormat format, int[]? stripLengths = null)
    {
        _data = (byte*)NativeMemory.Alloc((nuint)dataLength);
        DataLength = dataLength;
        Width = width;
        Height = height;
        Format = format;
        StripLengths = stripLengths;
    }

    ~CachePayload() => NativeMemory.Free(_data);

    // Only while a reference is held.
    public Span<byte> Data => new(_data, DataLength);
    public int DataLength { get; }
    public int Width { get; }
    public int Height { get; }
    public CacheFormat Format { get; }
    public int[]? StripLengths { get; }

    public static int GetPixelLength(int width, int height, CacheFormat format) => format switch
    {
        CacheFormat.I420 => YuvConversion.GetI420BufferSize(width, height),
        CacheFormat.LinearRgbaF16 => checked(width * height * 8),
        _ => checked(width * height * 4)
    };

    // pixels has rows of stride bytes. Those of I420 follow each other without a gap.
    public static CachePayload Create(byte* pixels, int stride, int width, int height, CacheFormat format)
    {
        int rowLength = GetRowLength(width, format);
        int length = GetPixelLength(width, height, format);
        if (length >= MinCompressedLength && TryCompress(pixels, stride, rowLength, length, width, height, format, out CachePayload? compressed))
            return compressed;

        var payload = new CachePayload(length, width, height, format);
        if (format == CacheFormat.I420)
            new ReadOnlySpan<byte>(pixels, length).CopyTo(payload.Data);
        else
            CopyRows(pixels, stride, payload._data, rowLength, rowLength, height);
        return payload;
    }

    public bool TryAddRef()
    {
        int current = Volatile.Read(ref _refCount);
        while (current > 0)
        {
            int observed = Interlocked.CompareExchange(ref _refCount, current + 1, current);
            if (observed == current)
                return true;
            current = observed;
        }

        return false;
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) != 0) return;

        NativeMemory.Free(_data);
        _data = null;
        GC.SuppressFinalize(this);
    }

    public Bitmap DecodeBitmap()
    {
        var bitmap = Format == CacheFormat.LinearRgbaF16
            ? Bitmap.CreateUninitialized(Width, Height, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb)
            : Bitmap.CreateUninitialized(Width, Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
        byte[]? rented = null;
        try
        {
            int rowLength = GetRowLength(Width, Format);
            if (StripLengths is not null && Format != CacheFormat.I420 && bitmap.RowBytes == rowLength)
            {
                Decompress((byte*)bitmap.Data);
                return bitmap;
            }

            if (StripLengths is not null) rented = ArrayPool<byte>.Shared.Rent(GetPixelLength(Width, Height, Format));
            fixed (byte* decompressed = rented)
            {
                if (rented is not null) Decompress(decompressed);
                byte* pixels = rented is null ? _data : decompressed;
                if (Format == CacheFormat.I420)
                    YuvConversion.I420ToBgra(pixels, (byte*)bitmap.Data, bitmap.RowBytes, Width, Height);
                else
                    CopyRows(pixels, rowLength, (byte*)bitmap.Data, bitmap.RowBytes, rowLength, Height);
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static int GetRowLength(int width, CacheFormat format) => format switch
    {
        CacheFormat.I420 => width,
        CacheFormat.LinearRgbaF16 => width * 8,
        _ => width * 4
    };

    // The differences to the row above are smaller than the pixels, but not those of half floats.
    private static bool HasRowDifferences(CacheFormat format) => format != CacheFormat.LinearRgbaF16;

    private static (int Start, int End) GetStrip(int index, int rowLength, int length)
    {
        int rows = (length + rowLength - 1) / rowLength;
        return (Edge(index), Edge(index + 1));

        int Edge(int i) => Math.Min((int)((long)rows * i / StripCount) * rowLength, length);
    }

    private static bool TryCompress(byte* pixels, int stride, int rowLength, int length, int width, int height, CacheFormat format,
        [NotNullWhen(true)] out CachePayload? payload)
    {
        var strips = new byte[StripCount][];
        int[] lengths = new int[StripCount];
        try
        {
            Parallel.For(0, StripCount, s_parallel, i =>
            {
                (int start, int end) = GetStrip(i, rowLength, length);
                byte[] rows = ArrayPool<byte>.Shared.Rent(end - start);
                try
                {
                    for (int at = start; at < end; at += rowLength)
                    {
                        byte* row = pixels + (long)(at / rowLength) * stride;
                        var source = new ReadOnlySpan<byte>(row, Math.Min(rowLength, end - at));
                        Span<byte> target = rows.AsSpan(at - start, source.Length);
                        if (at == start || !HasRowDifferences(format))
                            source.CopyTo(target);
                        else
                            Subtract(source, new ReadOnlySpan<byte>(row - stride, source.Length), target);
                    }

                    strips[i] = ArrayPool<byte>.Shared.Rent(checked((int)ZstandardEncoder.GetMaxCompressedLength(end - start)));
                    using var encoder = new ZstandardEncoder(Quality);
                    if (encoder.Compress(rows.AsSpan(0, end - start), strips[i], out _, out lengths[i], isFinalBlock: true) != OperationStatus.Done)
                        throw new InvalidOperationException("Could not compress a frame.");
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rows);
                }
            });

            int total = lengths.Sum();
            payload = null;
            if (total >= length) return false;

            payload = new CachePayload(total, width, height, format, lengths);
            int offset = 0;
            for (int i = 0; i < StripCount; offset += lengths[i++])
                strips[i].AsSpan(0, lengths[i]).CopyTo(payload.Data[offset..]);
            return true;
        }
        finally
        {
            foreach (byte[]? strip in strips)
            {
                if (strip is not null) ArrayPool<byte>.Shared.Return(strip);
            }
        }
    }

    private void Decompress(byte* pixels)
    {
        int rowLength = GetRowLength(Width, Format);
        int length = GetPixelLength(Width, Height, Format);
        int[] lengths = StripLengths!;
        Parallel.For(0, StripCount, s_parallel, i =>
        {
            (int start, int end) = GetStrip(i, rowLength, length);
            using var decoder = new ZstandardDecoder();
            OperationStatus status = decoder.Decompress(Data.Slice(lengths.Take(i).Sum(), lengths[i]), new Span<byte>(pixels + start, end - start),
                out _, out int written);
            if (status != OperationStatus.Done || written != end - start) throw new InvalidDataException();
            if (!HasRowDifferences(Format)) return;

            for (int at = start + rowLength; at < end; at += rowLength)
            {
                var row = new Span<byte>(pixels + at, Math.Min(rowLength, end - at));
                Add(row, new ReadOnlySpan<byte>(pixels + at - rowLength, row.Length));
            }
        });
    }

    private static void Subtract(ReadOnlySpan<byte> row, ReadOnlySpan<byte> above, Span<byte> target)
    {
        int i = 0;
        for (; i <= row.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            (new Vector<byte>(row[i..]) - new Vector<byte>(above[i..])).CopyTo(target[i..]);
        for (; i < row.Length; i++)
            target[i] = unchecked((byte)(row[i] - above[i]));
    }

    private static void Add(Span<byte> row, ReadOnlySpan<byte> above)
    {
        int i = 0;
        for (; i <= row.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            (new Vector<byte>(row[i..]) + new Vector<byte>(above[i..])).CopyTo(row[i..]);
        for (; i < row.Length; i++)
            row[i] = unchecked((byte)(row[i] + above[i]));
    }

    private static void CopyRows(byte* src, int srcStride, byte* dst, int dstStride, int rowBytes, int rows)
    {
        if (srcStride == dstStride)
        {
            long length = (long)rowBytes * rows;
            Buffer.MemoryCopy(src, dst, length, length);
            return;
        }

        for (int y = 0; y < rows; y++)
        {
            Buffer.MemoryCopy(src + (long)y * srcStride, dst + (long)y * dstStride, rowBytes, rowBytes);
        }
    }
}
