using System.Buffers;
using System.Diagnostics.CodeAnalysis;

using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Source;

using SkiaSharp;

namespace Beutl.Models;

public partial class FrameCacheManager
{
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

        // Rendered to be played later, rather than kept because it was shown. Those go last when something needs room.
        public bool IsKept { get; set; }

        // The generation of the store that has got it. One that the store has dropped since then to make room does not go there
        // again before it leaves memory.
        public int? StoredIn { get; set; }

        public bool IsStale { get; set; }

        public PreviewRenderDiagnostics Diagnostics { get; private set; }

        public CachePayload? ReplacePayload(CachePayload payload, PreviewRenderDiagnostics diagnostics)
        {
            CachePayload? old = _payload;
            _payload = payload;
            IsStale = false;
            StoredIn = null;
            Diagnostics = diagnostics;
            LastAccessTime = DateTime.UtcNow;
            AccessSequence = Interlocked.Increment(ref s_nextAccessSequence);
            return old;
        }

        public void Refresh()
        {
            LastAccessTime = DateTime.UtcNow;
            AccessSequence = Interlocked.Increment(ref s_nextAccessSequence);
        }

        // Without counting as a use.
        public CachePayload? Payload => IsStale ? null : _payload;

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
            var colorType = options.PreserveLinearLight ? BitmapColorType.RgbaF16 : BitmapColorType.Bgra8888;
            var colorSpace = options.PreserveLinearLight ? BitmapColorSpace.LinearSrgb : BitmapColorSpace.Srgb;
            Bitmap current = bitmap;
            bool ownsCurrentBitmap = false;

            try
            {
                // Alpha type is part of the stored representation: the branch below draws into a
                // Premul surface, so unpremultiplied input that skipped it would be read as premultiplied.
                if (newSize.Width < size.Width ||
                    newSize.Height < size.Height ||
                    bitmap.ColorType != colorType ||
                    bitmap.AlphaType != BitmapAlphaType.Premul ||
                    bitmap.ColorSpace != colorSpace)
                {
                    var newWidth = Math.Min(size.Width, newSize.Width);
                    var newHeight = Math.Min(size.Height, newSize.Height);
                    var resized = new SKBitmap(new SKImageInfo(
                        newWidth, newHeight, colorType.ToSKColorType(), SKAlphaType.Premul, colorSpace.SKColorSpace));
                    // SKBitmap.Resize cannot dither (it takes no SKPaint) and only DrawImage takes
                    // SKSamplingOptions, so the linear downscale has to go through an SKImage.
                    using (var canvas = new SKCanvas(resized))
                    using (var paint = new SKPaint { BlendMode = SKBlendMode.Src, IsDither = !options.PreserveLinearLight })
                    using (var image = current.CreateImageWithoutCopy())
                    {
                        canvas.DrawImage(image, new SKRect(0, 0, newWidth, newHeight),
                            new SKSamplingOptions(SKFilterMode.Linear), paint);
                    }

                    var resizedBitmap = Bitmap.FromFixedLayout(resized);
                    current = resizedBitmap;
                    ownsCurrentBitmap = true;
                }

                if (!options.PreserveLinearLight && options.ColorType == FrameCacheColorType.YUV)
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

                        return new CachePayload(yuvData, yuvSize, w, h, CacheFormat.I420);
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
                    int dstStride = w * current.BytesPerPixel;
                    int byteCount = dstStride * h;
                    byte[] data = ArrayPool<byte>.Shared.Rent(byteCount);
                    try
                    {
                        fixed (byte* dstBase = data)
                        {
                            CachePayload.CopyRows((byte*)current.Data, current.RowBytes, dstBase, dstStride, dstStride, h);
                        }

                        return new CachePayload(data, byteCount, w, h,
                            options.PreserveLinearLight ? CacheFormat.LinearRgbaF16 : CacheFormat.Bgra8888);
                    }
                    catch
                    {
                        ArrayPool<byte>.Shared.Return(data);
                        throw;
                    }
                }
            }
            finally
            {
                if (ownsCurrentBitmap) current.Dispose();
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
