using SkiaSharp;

namespace Beutl.Graphics3DTests;

/// <summary>Linear premultiplied RGBA pixels as floats, shared by rendered frames and golden PNGs.</summary>
internal sealed class LinearImage
{
    public LinearImage(int width, int height, float[] pixels)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentNullException.ThrowIfNull(pixels);
        if (pixels.Length != width * height * 4)
        {
            throw new ArgumentException(
                $"Expected {width * height * 4} floats for {width}x{height}, got {pixels.Length}.",
                nameof(pixels)
            );
        }

        Width = width;
        Height = height;
        Pixels = pixels;
    }

    public int Width { get; }

    public int Height { get; }

    public float[] Pixels { get; }

    public static LinearImage Filled(int width, int height, float red, float green, float blue)
    {
        var pixels = new float[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = red;
            pixels[i + 1] = green;
            pixels[i + 2] = blue;
            pixels[i + 3] = 1f;
        }

        return new LinearImage(width, height, pixels);
    }
}

/// <summary>Inclusive pixel rectangle; an empty box has <see cref="IsEmpty"/> set and zero size.</summary>
internal readonly record struct PixelBox(int Left, int Top, int Right, int Bottom)
{
    public bool IsEmpty => Right < Left || Bottom < Top;

    public int Width => IsEmpty ? 0 : Right - Left + 1;

    public int Height => IsEmpty ? 0 : Bottom - Top + 1;

    public override string ToString() => IsEmpty ? "none" : $"x {Left}..{Right}, y {Top}..{Bottom} ({Width}x{Height})";
}

internal sealed record GoldenComparison(
    double MeanError,
    double OutlierRatio,
    int OutlierCount,
    int PixelCount,
    double MaxDifference,
    int MaxX,
    int MaxY,
    int MaxChannel,
    PixelBox OutlierBounds
)
{
    public bool MeansWithinLimit => MeanError <= GoldenImage.MaxMeanError;

    public bool OutliersWithinLimit => OutlierRatio <= GoldenImage.MaxOutlierRatio;

    public bool Passes => MeansWithinLimit && OutliersWithinLimit;

    public string FailureReasons()
    {
        var reasons = new List<string>();
        if (!MeansWithinLimit)
            reasons.Add($"MeanError exceeds limit {GoldenImage.MaxMeanError:F4}");
        if (!OutliersWithinLimit)
            reasons.Add($"OutlierRatio exceeds limit {GoldenImage.MaxOutlierRatio:F4}");
        return string.Join("; ", reasons);
    }
}

/// <summary>Loads, saves, and compares the 3D golden PNGs in linear light.</summary>
internal static class GoldenImage
{
    // Per-channel linear difference above which a pixel counts as changed. It absorbs MSAA fragment-position
    // differences between SwiftShader and hardware drivers and half-float rounding.
    internal const float OutlierThreshold = 0.04f;

    // Average linear error across the picture. Storing the pictures with 8 bits costs up to 0.0015 in the bright
    // skybox scene on every driver, while a systematic change to shading, lighting, or tone moves the average past it.
    internal const double MaxMeanError = 0.003;

    // Share of pixels allowed past OutlierThreshold. Silhouette and shadow edges shift by a fraction of a pixel
    // between drivers: up to 0.0007 across MoltenVK, AMD and SwiftShader. Losing MSAA changes 0.0095 of the
    // primitives scene, so the limit has to stay well below that.
    internal const double MaxOutlierRatio = 0.003;

    // Update mode rejects a picture that clips more than half a percent of its pixels, since clipping hides
    // further lighting changes.
    internal const double MaxClippedPixelRatio = 0.005;

    public static LinearImage LoadPng(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        using SKCodec? codec = SKCodec.Create(path);
        if (codec is null)
            throw new InvalidDataException($"Could not decode PNG '{path}'.");

        SKImageInfo sourceInfo = codec.Info;
        var info = new SKImageInfo(
            sourceInfo.Width,
            sourceInfo.Height,
            SKColorType.Rgba8888,
            SKAlphaType.Unpremul,
            SKColorSpace.CreateSrgb()
        );
        using SKBitmap? bitmap = SKBitmap.Decode(codec, info);
        if (bitmap is null)
            throw new InvalidDataException($"Could not decode PNG '{path}'.");

        int width = info.Width;
        int height = info.Height;
        int stride = bitmap.RowBytes;
        ReadOnlySpan<byte> bytes = bitmap.GetPixelSpan();
        var pixels = new float[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < width; x++)
            {
                int source = row + (x * 4);
                int destination = ((y * width) + x) * 4;
                pixels[destination] = SrgbToLinear(bytes[source] / 255f);
                pixels[destination + 1] = SrgbToLinear(bytes[source + 1] / 255f);
                pixels[destination + 2] = SrgbToLinear(bytes[source + 2] / 255f);
                pixels[destination + 3] = bytes[source + 3] / 255f;
            }
        }

        return new LinearImage(width, height, pixels);
    }

    /// <summary>Writes an opaque RGBA PNG after clamping linear values to 0..1 and encoding them as sRGB.</summary>
    public static void SavePng(string path, LinearImage image)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(image);

        var info = new SKImageInfo(
            image.Width,
            image.Height,
            SKColorType.Rgba8888,
            SKAlphaType.Unpremul,
            SKColorSpace.CreateSrgb()
        );
        using var bitmap = new SKBitmap(info);
        int stride = bitmap.RowBytes;
        Span<byte> bytes = bitmap.GetPixelSpan();
        for (int y = 0; y < image.Height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < image.Width; x++)
            {
                int source = ((y * image.Width) + x) * 4;
                int destination = row + (x * 4);
                bytes[destination] = EncodeSrgbByte(image.Pixels[source]);
                bytes[destination + 1] = EncodeSrgbByte(image.Pixels[source + 1]);
                bytes[destination + 2] = EncodeSrgbByte(image.Pixels[source + 2]);
                bytes[destination + 3] = 255;
            }
        }

        using SKData? data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        if (data is null)
            throw new InvalidOperationException($"Failed to encode PNG '{path}'.");

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using FileStream stream = File.Create(path);
        data.SaveTo(stream);
    }

    public static GoldenComparison Compare(LinearImage expected, LinearImage actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        if (expected.Width != actual.Width || expected.Height != actual.Height)
        {
            throw new InvalidOperationException(
                $"Image sizes differ: expected {expected.Width}x{expected.Height}, actual {actual.Width}x{actual.Height}."
            );
        }

        int width = expected.Width;
        int height = expected.Height;
        int pixelCount = checked(width * height);
        double sum = 0;
        double maxDifference = -1;
        int maxX = 0;
        int maxY = 0;
        int maxChannel = 0;
        int outlierCount = 0;
        int minLeft = width;
        int minTop = height;
        int maxRight = -1;
        int maxBottom = -1;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int offset = ((y * width) + x) * 4;
                double pixelMax = 0;
                int pixelChannel = 0;
                for (int channel = 0; channel < 3; channel++)
                {
                    double expectedValue = Math.Clamp((double)expected.Pixels[offset + channel], 0.0, 1.0);
                    double actualValue = Math.Clamp((double)actual.Pixels[offset + channel], 0.0, 1.0);
                    double difference = Math.Abs(actualValue - expectedValue);
                    sum += difference;
                    if (difference > pixelMax)
                    {
                        pixelMax = difference;
                        pixelChannel = channel;
                    }
                }

                if (pixelMax > maxDifference)
                {
                    maxDifference = pixelMax;
                    maxX = x;
                    maxY = y;
                    maxChannel = pixelChannel;
                }

                if (pixelMax > OutlierThreshold)
                {
                    outlierCount++;
                    minLeft = Math.Min(minLeft, x);
                    minTop = Math.Min(minTop, y);
                    maxRight = Math.Max(maxRight, x);
                    maxBottom = Math.Max(maxBottom, y);
                }
            }
        }

        double meanError = sum / (pixelCount * 3.0);
        double outlierRatio = outlierCount / (double)pixelCount;
        return new GoldenComparison(
            meanError,
            outlierRatio,
            outlierCount,
            pixelCount,
            Math.Max(maxDifference, 0),
            maxX,
            maxY,
            maxChannel,
            new PixelBox(minLeft, minTop, maxRight, maxBottom)
        );
    }

    /// <summary>Creates an opaque picture of the absolute difference multiplied by 8, clamped to 0..1.</summary>
    public static LinearImage CreateDifferenceImage(LinearImage expected, LinearImage actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        if (expected.Width != actual.Width || expected.Height != actual.Height)
        {
            throw new InvalidOperationException(
                $"Image sizes differ: expected {expected.Width}x{expected.Height}, actual {actual.Width}x{actual.Height}."
            );
        }

        int width = expected.Width;
        int height = expected.Height;
        var pixels = new float[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            for (int channel = 0; channel < 3; channel++)
            {
                double e = Math.Clamp((double)expected.Pixels[i + channel], 0.0, 1.0);
                double a = Math.Clamp((double)actual.Pixels[i + channel], 0.0, 1.0);
                pixels[i + channel] = (float)Math.Clamp(Math.Abs(a - e) * 8.0, 0.0, 1.0);
            }

            pixels[i + 3] = 1f;
        }

        return new LinearImage(width, height, pixels);
    }

    public static int CountClippedPixels(LinearImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        int clipped = 0;
        for (int i = 0; i < image.Pixels.Length; i += 4)
        {
            // Negated so that NaN counts too: it would be saved as black.
            if (!(image.Pixels[i] <= 1f && image.Pixels[i + 1] <= 1f && image.Pixels[i + 2] <= 1f))
                clipped++;
        }

        return clipped;
    }

    public static void EnsureNotClipped(string sceneName, LinearImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        int clipped = CountClippedPixels(image);
        int total = image.Width * image.Height;
        double ratio = clipped / (double)total;
        if (ratio <= MaxClippedPixelRatio)
            return;

        float maximum = 0;
        for (int i = 0; i < image.Pixels.Length; i += 4)
        {
            maximum = MathF.Max(
                maximum,
                MathF.Max(image.Pixels[i], MathF.Max(image.Pixels[i + 1], image.Pixels[i + 2]))
            );
        }

        throw new InvalidOperationException(
            $"Scene '{sceneName}' clips {clipped} of {total} pixels ({ratio:F4} of the picture, limit {MaxClippedPixelRatio:F4}) "
                + $"with a channel above 1.0; the largest value is {maximum:F3}. Lower the light intensities so the golden picture fits "
                + "in 0..1 before writing it."
        );
    }

    internal static float LinearToSrgb(float linear)
    {
        linear = Math.Clamp(linear, 0f, 1f);
        return linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
    }

    internal static float SrgbToLinear(float srgb)
    {
        srgb = Math.Clamp(srgb, 0f, 1f);
        return srgb <= 0.04045f ? srgb / 12.92f : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);
    }

    internal static byte EncodeSrgbByte(float linear) =>
        (byte)Math.Clamp((int)MathF.Round(LinearToSrgb(linear) * 255f, MidpointRounding.AwayFromZero), 0, 255);
}
