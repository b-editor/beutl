using SkiaSharp;

namespace Beutl.Media.Mattes;

/// <summary>What of a picture belongs to its subjects: 255 where it does, 0 where the background is.</summary>
/// <remarks>
/// It covers the whole picture whatever the picture's size and shape, so it is stretched over it. It does not change, and can be read from
/// any thread.
/// </remarks>
public sealed class BackgroundMatte
{
    private readonly byte[] _values;
    private readonly Lazy<SKImage> _image;

    /// <param name="width">The pixels of a row.</param>
    /// <param name="height">The number of rows.</param>
    /// <param name="values">See <see cref="Values"/>. The array is not copied, so nothing may write to it afterwards.</param>
    public BackgroundMatte(int width, int height, byte[] values)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length != width * height)
            throw new ArgumentException("A matte has one value per pixel.", nameof(values));

        Width = width;
        Height = height;
        _values = values;
        _image = new Lazy<SKImage>(CreateImage);
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>The rows from top to bottom, one byte per pixel.</summary>
    public ReadOnlySpan<byte> Values => _values;

    // Raster memory of its own, so that the collector may free it from any thread.
    internal SKImage Image => _image.Value;

    private SKImage CreateImage()
        => SKImage.FromPixelCopy(new SKImageInfo(Width, Height, SKColorType.Alpha8, SKAlphaType.Premul), _values, Width);
}
