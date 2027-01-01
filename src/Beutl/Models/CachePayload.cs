using System.Buffers;

using Beutl.Media;

namespace Beutl.Models;

// Written into the files of the frame store, so a value keeps its meaning.
internal enum CacheFormat
{
    Bgra8888,
    I420,
    LinearRgbaF16
}

// The pixels of a frame as the frame cache holds them. What holds it beside its maker takes a reference of its own.
internal sealed class CachePayload(byte[] data, int dataLength, int width, int height, CacheFormat format)
{
    private int _refCount = 1;

    public byte[] Data { get; } = data;
    public int DataLength { get; } = dataLength;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public CacheFormat Format { get; } = format;

    public static int GetDataLength(int width, int height, CacheFormat format) => format switch
    {
        CacheFormat.I420 => YuvConversion.GetI420BufferSize(width, height),
        CacheFormat.LinearRgbaF16 => checked(width * height * 8),
        _ => checked(width * height * 4)
    };

    public static CachePayload Rent(int dataLength, int width, int height, CacheFormat format)
        => new(ArrayPool<byte>.Shared.Rent(dataLength), dataLength, width, height, format);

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
        if (Interlocked.Decrement(ref _refCount) == 0 && Data.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(Data);
        }
    }

    public unsafe Bitmap DecodeBitmap()
    {
        var bitmap = Format == CacheFormat.LinearRgbaF16
            ? Bitmap.CreateUninitialized(Width, Height, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb)
            : Bitmap.CreateUninitialized(Width, Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
        try
        {
            if (Format != CacheFormat.I420)
            {
                fixed (byte* srcBase = Data)
                {
                    int stride = Width * bitmap.BytesPerPixel;
                    CopyRows(srcBase, stride, (byte*)bitmap.Data, bitmap.RowBytes, stride, Height);
                }
            }
            else
            {
                fixed (byte* yuvPtr = Data)
                {
                    YuvConversion.I420ToBgra(yuvPtr, (byte*)bitmap.Data, bitmap.RowBytes, Width, Height);
                }
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    internal static unsafe void CopyRows(byte* src, int srcStride, byte* dst, int dstStride, int rowBytes, int rows)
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
