using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

[TestFixture]
[NonParallelizable]
public sealed class PixelSortComputeTests
{
    [TestCase(PixelSortDirection.Horizontal, true)]
    [TestCase(PixelSortDirection.Horizontal, false)]
    [TestCase(PixelSortDirection.Vertical, true)]
    [TestCase(PixelSortDirection.Vertical, false)]
    public void MultiSegmentMixedLengths_MatchesCpuReference(PixelSortDirection direction, bool ascending)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            const int lineLen = 300;
            const int lineCount = 8;
            int width = direction == PixelSortDirection.Horizontal ? lineLen : lineCount;
            int height = direction == PixelSortDirection.Horizontal ? lineCount : lineLen;

            using RenderTarget source = CreatePatternTarget(width, height, direction, seed: 42);
            using RenderTarget result = ApplyPixelSort(
                source,
                PixelSortKey.Luminance,
                direction,
                ascending,
                thresholdMin: 20f,
                thresholdMax: 80f);

            byte[] actual = result.Texture!.DownloadPixels();
            byte[] expected = SortOnCpu(
                source,
                PixelSortKey.Luminance,
                direction,
                ascending,
                thresholdMin: 0.20f,
                thresholdMax: 0.80f);

            Assert.That(actual, Is.EqualTo(expected));
        });
    }

    [TestCase(PixelSortDirection.Horizontal, true)]
    [TestCase(PixelSortDirection.Horizontal, false)]
    [TestCase(PixelSortDirection.Vertical, true)]
    [TestCase(PixelSortDirection.Vertical, false)]
    public void WideNonPowerOfTwoFullSpan_MatchesCpuReference(PixelSortDirection direction, bool ascending)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            const int lineLen = 517;
            const int lineCount = 4;
            int width = direction == PixelSortDirection.Horizontal ? lineLen : lineCount;
            int height = direction == PixelSortDirection.Horizontal ? lineCount : lineLen;

            using RenderTarget source = CreatePatternTarget(width, height, direction, seed: 99, includeTiesAndAlpha: true);
            using RenderTarget result = ApplyPixelSort(
                source,
                PixelSortKey.Luminance,
                direction,
                ascending,
                thresholdMin: 0f,
                thresholdMax: 100f);

            byte[] actual = result.Texture!.DownloadPixels();
            byte[] expected = SortOnCpu(
                source,
                PixelSortKey.Luminance,
                direction,
                ascending,
                thresholdMin: 0f,
                thresholdMax: 1f);

            Assert.That(actual, Is.EqualTo(expected));
        });
    }

    [TestCase(PixelSortDirection.Horizontal, true, 0f, 100f)]
    [TestCase(PixelSortDirection.Horizontal, false, 0f, 100f)]
    [TestCase(PixelSortDirection.Horizontal, false, 20f, 80f)]
    [TestCase(PixelSortDirection.Vertical, true, 0f, 100f)]
    [TestCase(PixelSortDirection.Vertical, false, 0f, 100f)]
    [TestCase(PixelSortDirection.Vertical, false, 20f, 80f)]
    public void UltraWideScanline_ExceedingSharedMemory_MatchesCpuReference(
        PixelSortDirection direction,
        bool ascending,
        float thresholdMin,
        float thresholdMax)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            // Exceeds MAX_SHARED (4032) to exercise the image-backed odd-even mergesort fallback path.
            const int lineLen = 4100;
            const int lineCount = 2;
            int width = direction == PixelSortDirection.Horizontal ? lineLen : lineCount;
            int height = direction == PixelSortDirection.Horizontal ? lineCount : lineLen;

            using RenderTarget source = CreatePatternTarget(width, height, direction, seed: 777, includeTiesAndAlpha: true);
            using RenderTarget result = ApplyPixelSort(
                source,
                PixelSortKey.Luminance,
                direction,
                ascending,
                thresholdMin,
                thresholdMax);

            byte[] actual = result.Texture!.DownloadPixels();
            byte[] expected = SortOnCpu(
                source,
                PixelSortKey.Luminance,
                direction,
                ascending,
                thresholdMin / 100f,
                thresholdMax / 100f);

            Assert.That(actual, Is.EqualTo(expected));
        });
    }

    [TestCase(PixelSortDirection.Horizontal, true)]
    [TestCase(PixelSortDirection.Vertical, false)]
    public void UltraWideScanline_WithThousandsOfTinySegments_MatchesCpuReference(PixelSortDirection direction, bool ascending)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            const int lineLen = 4100;
            const int lineCount = 2;
            int width = direction == PixelSortDirection.Horizontal ? lineLen : lineCount;
            int height = direction == PixelSortDirection.Horizontal ? lineCount : lineLen;

            using RenderTarget source = RenderTarget.Create(width, height)
                ?? throw new InvalidOperationException($"Could not create {width}x{height} RenderTarget.");
            var pixels = new Half[width * height * 4];
            for (int line = 0; line < lineCount; line++)
            {
                for (int pos = 0; pos < lineLen; pos++)
                {
                    int x = direction == PixelSortDirection.Horizontal ? pos : line;
                    int y = direction == PixelSortDirection.Horizontal ? line : pos;
                    int offset = ((y * width) + x) * 4;

                    // Anchors leave sortable runs of one, one and three pixels, over and over.
                    bool isAnchor = pos % 8 is 1 or 3 or 7;
                    pixels[offset] = (Half)(isAnchor ? 0.05f : 0.3f + (0.4f * ((pos * 13 + line) % 29) / 28f));
                    pixels[offset + 1] = (Half)((pos % 64) / 63f);
                    pixels[offset + 2] = (Half)((pos / 64) / 64f);
                    pixels[offset + 3] = Half.One;
                }
            }

            source.Texture!.Upload(MemoryMarshal.AsBytes(pixels.AsSpan()));

            using RenderTarget result = ApplyPixelSort(
                source, PixelSortKey.Red, direction, ascending, thresholdMin: 20f, thresholdMax: 80f);

            byte[] actual = result.Texture!.DownloadPixels();
            byte[] expected = SortOnCpu(
                source, PixelSortKey.Red, direction, ascending, thresholdMin: 0.20f, thresholdMax: 0.80f);

            Assert.That(actual, Is.EqualTo(expected));
        });
    }

    [TestCase(1, 1, PixelSortDirection.Horizontal)]
    [TestCase(1, 17, PixelSortDirection.Horizontal)]
    [TestCase(1, 17, PixelSortDirection.Vertical)]
    [TestCase(17, 1, PixelSortDirection.Horizontal)]
    [TestCase(17, 1, PixelSortDirection.Vertical)]
    public void EdgeDimensions_MatchCpuReference(int width, int height, PixelSortDirection direction)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using RenderTarget source = CreatePatternTarget(width, height, direction, seed: 123, includeTiesAndAlpha: true);
            using RenderTarget result = ApplyPixelSort(
                source,
                PixelSortKey.Luminance,
                direction,
                ascending: true,
                thresholdMin: 0f,
                thresholdMax: 100f);

            byte[] actual = result.Texture!.DownloadPixels();
            byte[] expected = SortOnCpu(
                source,
                PixelSortKey.Luminance,
                direction,
                ascending: true,
                thresholdMin: 0f,
                thresholdMax: 1f);

            Assert.That(actual, Is.EqualTo(expected));
        });
    }

    [TestCase(PixelSortDirection.Horizontal, true)]
    [TestCase(PixelSortDirection.Horizontal, false)]
    [TestCase(PixelSortDirection.Vertical, true)]
    [TestCase(PixelSortDirection.Vertical, false)]
    public void TieBreakingAndAlphaPreservation_MatchesCpuReference(PixelSortDirection direction, bool ascending)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            const int lineLen = 140;
            const int lineCount = 4;
            int width = direction == PixelSortDirection.Horizontal ? lineLen : lineCount;
            int height = direction == PixelSortDirection.Horizontal ? lineCount : lineLen;

            using RenderTarget source = RenderTarget.Create(width, height)
                ?? throw new InvalidOperationException($"Could not create {width}x{height} RenderTarget.");

            var pixels = new Half[width * height * 4];
            for (int line = 0; line < lineCount; line++)
            {
                for (int pos = 0; pos < lineLen; pos++)
                {
                    int x = direction == PixelSortDirection.Horizontal ? pos : line;
                    int y = direction == PixelSortDirection.Horizontal ? line : pos;
                    int offset = ((y * width) + x) * 4;

                    // Only 5 distinct Red keys across 140 pixels so every bucket has ~28 colliding ties,
                    // while G and B uniquely identify the original position and A uniquely identifies destination.
                    float r = pos == 35 ? 0.05f : 0.3f + (0.1f * ((pos * 3 + line) % 5));
                    float g = (pos % 64) / 63f;
                    float b = ((pos / 64) * 0.25f) + (line * 0.1f);
                    float a = 0.15f + (0.85f * ((pos * 7 + line) % 32) / 31f);

                    pixels[offset] = (Half)r;
                    pixels[offset + 1] = (Half)g;
                    pixels[offset + 2] = (Half)b;
                    pixels[offset + 3] = (Half)a;
                }
            }

            source.Texture!.Upload(MemoryMarshal.AsBytes(pixels.AsSpan()));

            using RenderTarget result = ApplyPixelSort(
                source,
                PixelSortKey.Red,
                direction,
                ascending,
                thresholdMin: 20f,
                thresholdMax: 80f);

            byte[] actual = result.Texture!.DownloadPixels();
            byte[] expected = SortOnCpu(
                source,
                PixelSortKey.Red,
                direction,
                ascending,
                thresholdMin: 0.20f,
                thresholdMax: 0.80f);

            Assert.That(actual, Is.EqualTo(expected));
        });
    }

    [Test]
    public void InvertedThreshold_TreatsAllPixelsAsAnchorsAndPreservesInput()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using RenderTarget source = CreatePatternTarget(64, 8, PixelSortDirection.Horizontal, seed: 7, includeTiesAndAlpha: true);
            byte[] original = source.Texture!.DownloadPixels();

            using RenderTarget result = ApplyPixelSort(
                source,
                PixelSortKey.Luminance,
                PixelSortDirection.Horizontal,
                ascending: true,
                thresholdMin: 80f,
                thresholdMax: 20f);

            byte[] actual = result.Texture!.DownloadPixels();
            Assert.That(actual, Is.EqualTo(original));
        });
    }

    private static RenderTarget CreatePatternTarget(
        int width,
        int height,
        PixelSortDirection direction,
        int seed,
        bool includeTiesAndAlpha = false)
    {
        RenderTarget target = RenderTarget.Create(width, height)
            ?? throw new InvalidOperationException($"Could not create {width}x{height} RenderTarget.");

        var random = new Random(seed);
        var pixels = new Half[width * height * 4];
        int lineLen = direction == PixelSortDirection.Horizontal ? width : height;
        int lineCount = direction == PixelSortDirection.Horizontal ? height : width;

        for (int line = 0; line < lineCount; line++)
        {
            for (int pos = 0; pos < lineLen; pos++)
            {
                int x = direction == PixelSortDirection.Horizontal ? pos : line;
                int y = direction == PixelSortDirection.Horizontal ? line : pos;
                int offset = ((y * width) + x) * 4;

                float r;
                float g;
                float b;
                // Deliberately create short segments (<= 64), long segments (> 64), and anchor runs.
                if (pos is 0 or 5 or 19 or 20 or 100 || (pos > 250 && pos % 11 == 0))
                {
                    // Anchor (luminance ~0.05 or ~0.95)
                    float v = (pos % 2 == 0) ? 0.05f : 0.95f;
                    r = g = b = v;
                }
                else if (includeTiesAndAlpha && pos % 7 == 0)
                {
                    // Duplicate luminance keys with distinct RGB channels to verify stable tie-breaking.
                    r = (pos % 14 == 0) ? 0.5f : 0.3f;
                    g = 0.5f;
                    b = (pos % 14 == 0) ? 0.5f : 1.0888f * 0.5f; // keep varied while exercising exact ties below
                    if (pos % 21 == 0)
                    {
                        r = 0.4f;
                        g = 0.4f;
                        b = 0.4f;
                    }
                }
                else
                {
                    r = (float)(0.25 + (random.NextDouble() * 0.5));
                    g = (float)(0.25 + (random.NextDouble() * 0.5));
                    b = (float)(0.25 + (random.NextDouble() * 0.5));
                }

                float a = includeTiesAndAlpha
                    ? (float)(0.2 + (0.8 * ((pos + line) % 16) / 15.0))
                    : 1f;

                pixels[offset] = (Half)r;
                pixels[offset + 1] = (Half)g;
                pixels[offset + 2] = (Half)b;
                pixels[offset + 3] = (Half)a;
            }
        }

        target.Texture!.Upload(MemoryMarshal.AsBytes(pixels.AsSpan()));
        return target;
    }

    private static RenderTarget ApplyPixelSort(
        RenderTarget source,
        PixelSortKey sortKey,
        PixelSortDirection direction,
        bool ascending,
        float thresholdMin,
        float thresholdMax)
    {
        var bounds = new Rect(0, 0, source.Width, source.Height);
        var effect = new PixelSortEffect();
        effect.Direction.Value = direction;
        effect.SortKey.Value = sortKey;
        effect.ThresholdMin.Value = thresholdMin;
        effect.ThresholdMax.Value = thresholdMax;
        effect.Ascending.Value = ascending;

        using FilterEffect.Resource resource = effect.ToResource(CompositionContext.Default);
        using var context = new FilterEffectContext(bounds);
        context.ApplyTransactional(resource);
        using var targets = new EffectTargets
        {
            new EffectTarget(source, bounds, EffectiveScale.At(1)),
        };
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(
            targets,
            builder,
            new(RenderIntent.Delivery, RenderRequestPurpose.Auxiliary)
            {
                OutputScale = 1,
                WorkingScale = 1,
                MaxWorkingScale = 1,
                DeviceGridOffset = default(Vector),
                UseExecutorManagedCanvas = true,
            });

        executor.Apply(context);

        RenderTarget applied = executor.CurrentTargets.Single().RenderTarget
            ?? throw new InvalidOperationException("The pixel-sort effect produced no target.");
        return applied.ShallowCopy();
    }

    private static byte[] SortOnCpu(
        RenderTarget source,
        PixelSortKey sortKey,
        PixelSortDirection direction,
        bool ascending,
        float thresholdMin,
        float thresholdMax)
    {
        int width = source.Width;
        int height = source.Height;
        Half[] pixels = MemoryMarshal.Cast<byte, Half>(source.Texture!.DownloadPixels()).ToArray();
        Half[] sorted = (Half[])pixels.Clone();

        int lineLen = direction == PixelSortDirection.Horizontal ? width : height;
        int lineCount = direction == PixelSortDirection.Horizontal ? height : width;

        for (int line = 0; line < lineCount; line++)
        {
            int PixelIndex(int position) => direction == PixelSortDirection.Horizontal
                ? (line * width) + position
                : (position * width) + line;

            int pos = 0;
            while (pos < lineLen)
            {
                float? firstKey = EncodedKey(pixels.AsSpan(PixelIndex(pos) * 4, 3), sortKey, thresholdMin, thresholdMax);
                if (!firstKey.HasValue)
                {
                    pos++;
                    continue;
                }

                int segStart = pos;
                var segment = new List<(float Key, int Pos)>();
                while (pos < lineLen)
                {
                    float? key = EncodedKey(pixels.AsSpan(PixelIndex(pos) * 4, 3), sortKey, thresholdMin, thresholdMax);
                    if (!key.HasValue)
                        break;
                    segment.Add((key.Value, pos));
                    pos++;
                }

                segment.Sort(static (a, b) =>
                {
                    int cmp = a.Key.CompareTo(b.Key);
                    return cmp != 0 ? cmp : a.Pos.CompareTo(b.Pos);
                });
                if (!ascending)
                    segment.Reverse();

                for (int i = 0; i < segment.Count; i++)
                {
                    int srcPixel = PixelIndex(segment[i].Pos);
                    int dstPixel = PixelIndex(segStart + i);
                    Array.Copy(pixels, srcPixel * 4, sorted, dstPixel * 4, 3);
                }
            }
        }

        return MemoryMarshal.AsBytes(sorted.AsSpan()).ToArray();
    }

    private static float? EncodedKey(ReadOnlySpan<Half> pixel, PixelSortKey key, float thresholdMin, float thresholdMax)
    {
        float r = (float)pixel[0];
        float g = (float)pixel[1];
        float b = (float)pixel[2];
        float max = Math.Max(r, Math.Max(g, b));
        float min = Math.Min(r, Math.Min(g, b));
        float delta = max - min;
        float hue = delta < 1e-5f
            ? 0f
            : max == r
                ? (((g - b) / delta) % 6f + 6f) % 6f
                : max == g
                    ? ((b - r) / delta) + 2f
                    : ((r - g) / delta) + 4f;
        float value = key switch
        {
            PixelSortKey.Luminance => (0.2126f * r) + (0.7152f * g) + (0.0722f * b),
            PixelSortKey.Hue => hue / 6f,
            PixelSortKey.Saturation => max < 1e-5f ? 0f : delta / max,
            PixelSortKey.Red => r,
            PixelSortKey.Green => g,
            PixelSortKey.Blue => b,
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };

        if (!(value >= thresholdMin && value <= thresholdMax))
            return null;

        return (float)(Half)Math.Max(1f / 255f, (value * 0.998f) + 0.001f);
    }
}
