using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.Models;

public partial class FrameCacheManager
{
    private static unsafe void CopyRows(byte* src, int srcStride, byte* dst, int dstStride, int rowBytes, int rows)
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

    private sealed class CachePayload(byte[] data, int dataLength, int width, int height, bool isYuv)
    {
        private int _refCount = 1;

        public byte[] Data { get; } = data;
        public int DataLength { get; } = dataLength;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public bool IsYuv { get; } = isYuv;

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
            var bitmap = Bitmap.CreateUninitialized(Width, Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
            try
            {
                if (!IsYuv)
                {
                    fixed (byte* srcBase = Data)
                    {
                        CopyRows(srcBase, Width * 4, (byte*)bitmap.Data, bitmap.RowBytes, Width * 4, Height);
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
    }

    private class CacheEntry : IDisposable
    {
        private static long s_nextAccessSequence;
        private CachePayload? _payload;

        public CacheEntry(CachePayload payload, PreviewRenderDiagnostics diagnostics)
        {
            _payload = payload;
            Diagnostics = diagnostics;
            LastAccessTime = DateTime.UtcNow;
            AccessSequence = Interlocked.Increment(ref s_nextAccessSequence);
        }

        public DateTime LastAccessTime { get; private set; }

        public long AccessSequence { get; private set; }

        public int ByteCount => _payload?.DataLength ?? 0;

        public bool IsLocked { get; set; }

        public bool IsStale { get; set; }

        public PreviewRenderDiagnostics Diagnostics { get; private set; }

        public CachePayload? ReplacePayload(CachePayload payload, PreviewRenderDiagnostics diagnostics)
        {
            CachePayload? old = _payload;
            _payload = payload;
            IsStale = false;
            Diagnostics = diagnostics;
            LastAccessTime = DateTime.UtcNow;
            AccessSequence = Interlocked.Increment(ref s_nextAccessSequence);
            return old;
        }

        public CachePayload? AcquirePayload()
        {
            LastAccessTime = DateTime.UtcNow;
            CachePayload? payload = _payload;
            if (IsStale || payload is null || !payload.TryAddRef())
                return null;

            AccessSequence = Interlocked.Increment(ref s_nextAccessSequence);
            return payload;
        }

        public static unsafe CachePayload Encode(Ref<Bitmap> bitmapRef, FrameCacheOptions options)
        {
            using Ref<Bitmap> retained = bitmapRef.Clone();
            var bitmap = retained.Value;
            PixelSize size = new(bitmap.Width, bitmap.Height);
            PixelSize newSize = options.GetSize(size);
            Bitmap current = bitmap;
            bool ownsCurrentBitmap = false;

            try
            {
                // Alpha type is part of the stored representation: the branch below draws into a
                // Premul surface, so unpremultiplied input that skipped it would be read as premultiplied.
                if (
                    newSize.Width < size.Width
                    || newSize.Height < size.Height
                    || bitmap.ColorType != BitmapColorType.Bgra8888
                    || bitmap.AlphaType != BitmapAlphaType.Premul
                    || bitmap.ColorSpace != BitmapColorSpace.Srgb
                )
                {
                    var newWidth = Math.Min(size.Width, newSize.Width);
                    var newHeight = Math.Min(size.Height, newSize.Height);
                    var resized = new SKBitmap(
                        new SKImageInfo(
                            newWidth,
                            newHeight,
                            SKColorType.Bgra8888,
                            SKAlphaType.Premul,
                            SKColorSpace.CreateSrgb()
                        )
                    );
                    // SKBitmap.Resize cannot dither (it takes no SKPaint) and only DrawImage takes
                    // SKSamplingOptions, so the linear downscale has to go through an SKImage.
                    using (var canvas = new SKCanvas(resized))
                    using (var paint = new SKPaint { BlendMode = SKBlendMode.Src, IsDither = true })
                    using (var image = current.CreateImageWithoutCopy())
                    {
                        canvas.DrawImage(
                            image,
                            new SKRect(0, 0, newWidth, newHeight),
                            new SKSamplingOptions(SKFilterMode.Linear),
                            paint
                        );
                    }

                    var resizedBitmap = Bitmap.FromFixedLayout(resized);
                    current = resizedBitmap;
                    ownsCurrentBitmap = true;
                }

                if (options.ColorType == FrameCacheColorType.YUV)
                {
                    int w = current.Width;
                    int h = current.Height;
                    int yuvSize = YuvConversion.GetI420BufferSize(w, h);
                    byte[] yuvData = ArrayPool<byte>.Shared.Rent(yuvSize);
                    try
                    {
                        fixed (byte* yuvPtr = yuvData)
                        {
                            YuvConversion.BgraToI420((byte*)current.Data, current.RowBytes, yuvPtr, w, h);
                        }

                        return new CachePayload(yuvData, yuvSize, w, h, isYuv: true);
                    }
                    catch
                    {
                        ArrayPool<byte>.Shared.Return(yuvData);
                        throw;
                    }
                }
                else
                {
                    int w = current.Width;
                    int h = current.Height;
                    int dstStride = w * 4;
                    int bgraSize = dstStride * h;
                    byte[] bgraData = ArrayPool<byte>.Shared.Rent(bgraSize);
                    try
                    {
                        fixed (byte* dstBase = bgraData)
                        {
                            CopyRows((byte*)current.Data, current.RowBytes, dstBase, dstStride, dstStride, h);
                        }

                        return new CachePayload(bgraData, bgraSize, w, h, isYuv: false);
                    }
                    catch
                    {
                        ArrayPool<byte>.Shared.Return(bgraData);
                        throw;
                    }
                }
            }
            finally
            {
                if (ownsCurrentBitmap)
                    current.Dispose();
            }
        }

        public void Dispose()
        {
            CachePayload? payload = _payload;
            _payload = null;
            payload?.Release();
        }
    }
}
