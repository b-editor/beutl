using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

[TestFixture]
[NonParallelizable]
public sealed class PixelSortExtensionTests
{
    private static readonly Vector4 s_clear = Vector4.Zero;
    private static readonly Vector4 s_red = new(0.5f, 0, 0, 1);
    private static readonly Vector4 s_green = new(0, 0.5f, 0, 1);
    private static readonly Vector4 s_blue = new(0, 0, 0.5f, 1);

    [Test]
    public void ApplyTo_WithAnExtension_ReplacesTheGatherPass()
    {
        using var context = new FilterEffectContext(new Rect(0, 0, 16, 16));
        using FilterEffect.Resource resource = CreateEffect(PixelSortDirection.Horizontal, PixelSortExtensionSide.End, length: 8)
            .ToResource(CompositionContext.Default);
        context.ApplyTransactional(resource);

        var item = (FEItem_ShaderGraph)context.GetOrderedItems().Single();
        Assert.That(item.Description.PassNames, Is.EqualTo(new[] { "dispatch", "sort", "edges", "extend" }));
    }

    [TestCase(PixelSortDirection.Horizontal, PixelSortExtensionSide.End, 10, 0, 34, 20)]
    [TestCase(PixelSortDirection.Horizontal, PixelSortExtensionSide.Start, 6, 0, 34, 20)]
    [TestCase(PixelSortDirection.Horizontal, PixelSortExtensionSide.Both, 6, 0, 38, 20)]
    [TestCase(PixelSortDirection.Vertical, PixelSortExtensionSide.End, 10, 0, 30, 24)]
    [TestCase(PixelSortDirection.Vertical, PixelSortExtensionSide.Start, 10, -4, 30, 24)]
    [TestCase(PixelSortDirection.Vertical, PixelSortExtensionSide.Both, 10, -4, 30, 28)]
    public void Extension_GrowsTheBoundsOnlyOnItsSide(
        PixelSortDirection direction, PixelSortExtensionSide side, float x, float y, float width, float height)
    {
        using var context = new FilterEffectContext(new Rect(10, 0, 30, 20));
        using FilterEffect.Resource resource = CreateEffect(direction, side, length: 4).ToResource(CompositionContext.Default);
        context.ApplyTransactional(resource);

        Assert.That(context.Bounds, Is.EqualTo(new Rect(x, y, width, height)));
    }

    [Test]
    public void Extension_DrawsTheEdgeColorsOutOverTransparentParts(
        [Values] PixelSortDirection direction, [Values] PixelSortExtensionSide side)
    {
        // Two parts with a gap of 8 between them, 2 clear pixels before the first and none after the second.
        Vector4[] line =
        [
            s_clear, s_clear, s_red, s_green,
            s_clear, s_clear, s_clear, s_clear, s_clear, s_clear, s_clear, s_clear,
            s_blue, s_red,
        ];

        Dictionary<int, Vector4> actual = Extend(line, direction, side, length: 3, decay: 0);

        var expected = Enumerable.Range(-3, line.Length + 6).ToDictionary(i => i, i => i >= 0 && i < line.Length ? line[i] : s_clear);
        if (side is PixelSortExtensionSide.End or PixelSortExtensionSide.Both)
        {
            expected[4] = expected[5] = expected[6] = s_green;
            expected[14] = expected[15] = expected[16] = s_red;
        }
        if (side is PixelSortExtensionSide.Start or PixelSortExtensionSide.Both)
        {
            expected[-1] = expected[0] = expected[1] = s_red;
            expected[9] = expected[10] = expected[11] = s_blue;
        }

        AssertLine(actual, expected);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Extension_TakesTheColorThatTheSortLeavesAtTheEdge(bool ascending)
    {
        Vector4[] line =
        [
            s_clear, Gray(0.4f), Gray(0.7f), Gray(0.3f), Gray(0.5f), s_clear, s_clear,
        ];

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal, PixelSortExtensionSide.Both, length: 1, decay: 0,
            sort: true, ascending: ascending);

        Vector4 first = Gray(ascending ? 0.3f : 0.7f);
        Vector4 last = Gray(ascending ? 0.7f : 0.3f);
        Assert.Multiple(() =>
        {
            AssertPixel(actual[0], first, 0);
            AssertPixel(actual[1], first, 1);
            AssertPixel(actual[4], last, 4);
            AssertPixel(actual[5], last, 5);
            AssertPixel(actual[6], s_clear, 6);
        });
    }

    [Test]
    public void AntialiasedPixel_IsSortedByItsOwnColor()
    {
        Vector4 dark = Gray(0.3f), middle = Gray(0.5f), bright = Gray(0.8f);
        // Premultiplied, the first pixel is the darkest of the three.
        Vector4[] line = [bright * 0.3f, middle, dark, s_clear, s_clear];

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal, PixelSortExtensionSide.End, length: 20, decay: 0,
            sort: true);

        AssertLine(actual, new() { [0] = dark * 0.3f, [1] = middle, [2] = bright, [3] = bright, [4] = bright });
    }

    [Test]
    public void TransparentPixels_AreNotSortedAsBlack()
    {
        Vector4 dark = Gray(0.3f), middle = Gray(0.5f), bright = Gray(0.8f);
        Vector4[] line = [s_clear, bright, dark, s_clear, s_clear, middle, s_clear];

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal, PixelSortExtensionSide.End, length: 1, decay: 0,
            sort: true, thresholdMin: 0);

        AssertLine(actual, new() { [0] = s_clear, [1] = dark, [2] = bright, [3] = bright, [4] = s_clear, [5] = middle, [6] = middle });
    }

    [TestCase(100f, 0.875f, 0.125f)]
    [TestCase(50f, 0.9375f, 0.5625f)]
    [TestCase(0f, 1f, 1f)]
    public void Decay_FadesTheExtensionTowardItsFarEnd(float decay, float first, float last)
    {
        first *= first;
        last *= last;
        Dictionary<int, Vector4> actual = Extend([s_red], PixelSortDirection.Horizontal, PixelSortExtensionSide.End, length: 4, decay);

        Assert.Multiple(() =>
        {
            AssertPixel(actual[0], s_red, 0);
            AssertPixel(actual[1], s_red * first, 1);
            AssertPixel(actual[4], s_red * last, 4);
        });
    }

    [Test]
    public void SoftEdgeCutOffByTheBounds_GoesOnAsAStreakOfTheSolidPart()
    {
        Dictionary<int, Vector4> actual = Extend([s_red * 0.3f, s_red, s_red * 0.6f, s_red * 0.2f], PixelSortDirection.Horizontal,
            PixelSortExtensionSide.Both, length: 20, decay: 0);

        AssertLine(actual, Enumerable.Range(-10, 24).ToDictionary(i => i, _ => s_red));
    }

    [Test]
    public void Length_CoversPartOfTheLastPixel()
    {
        Dictionary<int, Vector4> actual = Extend([s_red, s_clear, s_clear, s_clear], PixelSortDirection.Horizontal,
            PixelSortExtensionSide.End, length: 1.25f, decay: 0);

        Assert.Multiple(() =>
        {
            AssertPixel(actual[1], s_red, 1);
            AssertPixel(actual[2], s_red * 0.25f, 2);
            AssertPixel(actual[3], s_clear, 3);
        });
    }

    [Test]
    public void Length_IsMeasuredInLogicalPixels()
    {
        Vector4[] line = [s_red, s_red, .. Enumerable.Repeat(s_clear, 10)];

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal, PixelSortExtensionSide.End, length: 3, decay: 0, scale: 2);

        var expected = Enumerable.Range(0, line.Length).ToDictionary(i => i, i => i < 8 ? s_red : s_clear);
        AssertLine(actual, expected);
    }

    [Test]
    public void SoftEdge_ShowsTheStreakOfTheSolidPartThroughIt([Values] bool reversed)
    {
        // The edge repeats a step, as one that was scaled up does.
        Vector4[] line = [s_red, s_red, s_red * 0.8f, s_red * 0.4f, s_red * 0.4f, s_red * 0.1f, s_clear, s_clear, s_clear];
        if (reversed)
            Array.Reverse(line);

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal,
            reversed ? PixelSortExtensionSide.Start : PixelSortExtensionSide.End, length: 20, decay: 0);

        AssertLine(actual, Enumerable.Range(0, line.Length).ToDictionary(i => i, _ => s_red));
    }

    [Test]
    public void SoftEdgeOfATranslucentPart_IsFilledOnlyUpToItsAlpha()
    {
        Vector4[] line = [s_red * 0.5f, s_red * 0.5f, s_red * 0.4f, s_red * 0.2f, s_clear, s_clear];

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal, PixelSortExtensionSide.End, length: 20, decay: 0);

        AssertLine(actual, Enumerable.Range(0, line.Length).ToDictionary(i => i, _ => s_red * 0.5f));
    }

    [Test]
    public void SoftStartOfAPart_ShowsTheStreakOfThePartBeforeIt([Values] bool reversed)
    {
        Vector4[] line = [s_red, s_clear, s_clear, s_green * 0.25f, s_green, s_green];
        if (reversed)
            Array.Reverse(line);

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal,
            reversed ? PixelSortExtensionSide.Start : PixelSortExtensionSide.End, length: 20, decay: 0);

        int soft = reversed ? 2 : 3;
        AssertPixel(actual[soft], (s_green * 0.25f) + (s_red * 0.75f), soft);
    }

    [Test]
    public void TranslucentPart_LetsTheStreakOfAnotherPartThrough([Values] bool reversed)
    {
        Vector4[] line = [s_red, s_clear, s_green * 0.5f, s_green * 0.5f, s_clear, s_clear];
        if (reversed)
            Array.Reverse(line);

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal,
            reversed ? PixelSortExtensionSide.Start : PixelSortExtensionSide.End, length: 20, decay: 0);

        Vector4 both = (s_red + s_green) * 0.5f;
        Vector4[] expected = [s_red, s_red, both, both, both, both];
        AssertLine(actual, Enumerable.Range(0, line.Length).ToDictionary(i => i, i => expected[reversed ? line.Length - 1 - i : i]));
    }

    [Test]
    public void TranslucentInside_ShowsTheStreakBehindIt()
    {
        Vector4[] line = [s_red, s_green * 0.5f, s_green * 0.4f, s_green * 0.5f, s_blue];

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal, PixelSortExtensionSide.End, length: 20, decay: 0);

        AssertLine(actual, Enumerable.Range(0, line.Length).ToDictionary(i => i, i => line[i] + (s_red * (1 - line[i].W))));
    }

    [Test]
    public void UnevenTranslucentPart_DoesNotGetDenserThanItsEdges([Values] PixelSortExtensionSide side)
    {
        Vector4[] line = [s_clear, s_red * 0.5f, s_red * 0.4f, s_red * 0.5f, s_red * 0.45f, s_red * 0.5f, s_clear];

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal, side, length: 1.9f, decay: 0);

        for (int i = -1; i <= line.Length; i++)
            Assert.That(actual.GetValueOrDefault(i).W, Is.LessThan(0.502f), $"Pixel {i}");
        AssertPixel(actual[side == PixelSortExtensionSide.Start ? 0 : line.Length - 1], s_red * 0.5f, 0);
    }

    [Test]
    public void StreaksThatMeet_BlendFromOneEdgeIntoTheOther()
    {
        Vector4[] line = [s_red, .. Enumerable.Repeat(s_clear, 9), s_blue];

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal, PixelSortExtensionSide.Both, length: 20, decay: 0);

        var expected = Enumerable.Range(0, line.Length).ToDictionary(i => i, i => Vector4.Lerp(s_red, s_blue, i / 10f));
        AssertLine(actual, expected);
    }

    [Test]
    public void TransparentPicture_StaysTransparent()
    {
        Vector4[] line = [s_clear, s_clear, s_clear];

        Dictionary<int, Vector4> actual = Extend(line, PixelSortDirection.Horizontal, PixelSortExtensionSide.Both, length: 5, decay: 0);

        AssertLine(actual, Enumerable.Range(-5, 13).ToDictionary(i => i, _ => s_clear));
    }

    // The output holds only what a request needs of it, so a part has to find the same pixels as the whole does.
    [TestCase(PixelSortDirection.Horizontal, 1f)]
    [TestCase(PixelSortDirection.Vertical, 1f)]
    [TestCase(PixelSortDirection.Horizontal, 1.5f)]
    public void PartOfTheFrame_MatchesTheWholeFrame(PixelSortDirection direction, float scale)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var frame = new PixelSize(900, 700);
            var region = new Rect(500, 380, 300, 260);
            var shape = new EllipseShape { Width = { Value = 200.5f }, Height = { Value = 160.5f } };
            var gradient = new LinearGradientBrush { GradientStops = { new(Colors.Orange, 0), new(Colors.DarkBlue, 1) } };
            shape.Fill.Value = gradient;
            shape.FilterEffect.Value = CreateEffect(direction, PixelSortExtensionSide.Both, length: 600);
            using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);

            using Bitmap whole = GoldenImageHarness.RenderAtScale(resource, frame, scale, clearColor: Colors.Transparent);
            using Bitmap part = GoldenImageHarness.RenderAtScale(resource, frame, scale, region, Colors.Transparent);

            int difference = 0, covered = 0;
            for (int y = (int)(region.Y * scale); y < (int)(region.Bottom * scale); y++)
            {
                ReadOnlySpan<Half> wholeRow = MemoryMarshal.Cast<byte, Half>(whole.GetRow(y));
                ReadOnlySpan<Half> partRow = MemoryMarshal.Cast<byte, Half>(part.GetRow(y));
                for (int i = (int)(region.X * scale) * 4; i < (int)(region.Right * scale) * 4; i++)
                {
                    if (Math.Abs((float)wholeRow[i] - (float)partRow[i]) > 0.002f)
                        difference++;
                    if (wholeRow[i] > Half.Zero)
                        covered++;
                }
            }
            Assert.Multiple(() =>
            {
                Assert.That(covered, Is.GreaterThan(10000), "The streak has to reach the region.");
                Assert.That(difference, Is.Zero);
            });
        });
    }

    private static Vector4 Gray(float value) => new(value, value, value, 1);

    private static PixelSortEffect CreateEffect(PixelSortDirection direction, PixelSortExtensionSide side, float length)
    {
        var effect = new PixelSortEffect();
        effect.Direction.Value = direction;
        effect.ExtensionSide.Value = side;
        effect.ExtensionLength.Value = length;
        return effect;
    }

    // Applies the effect to a picture of several scanlines, of which only the middle one holds the line, and returns that
    // scanline by position in the picture. Unless it sorts, every pixel is an anchor.
    private static Dictionary<int, Vector4> Extend(Vector4[] line, PixelSortDirection direction, PixelSortExtensionSide side,
        float length, float decay, bool sort = false, bool ascending = true, float thresholdMin = 20, float scale = 1)
    {
        VulkanTestEnvironment.EnsureAvailable();
        return VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            const int lineCount = 3;
            bool horizontal = direction == PixelSortDirection.Horizontal;
            int width = horizontal ? line.Length : lineCount;
            int height = horizontal ? lineCount : line.Length;
            using RenderTarget source = RenderTarget.Create(width, height)
                ?? throw new InvalidOperationException("Could not create the source.");
            var pixels = new Half[width * height * 4];
            for (int i = 0; i < line.Length; i++)
            {
                int offset = (horizontal ? (width + i) : ((i * width) + 1)) * 4;
                for (int channel = 0; channel < 4; channel++)
                    pixels[offset + channel] = (Half)line[i][channel];
            }
            source.Texture!.Upload(MemoryMarshal.AsBytes(pixels.AsSpan()));

            PixelSortEffect effect = CreateEffect(direction, side, length);
            effect.ExtensionDecay.Value = decay;
            effect.Ascending.Value = ascending;
            effect.ThresholdMin.Value = sort ? thresholdMin : 100;
            effect.ThresholdMax.Value = sort ? 100 : 0;

            var bounds = new Rect(0, 0, width / scale, height / scale);
            using FilterEffect.Resource resource = effect.ToResource(CompositionContext.Default);
            using var context = new FilterEffectContext(bounds);
            context.ApplyTransactional(resource);
            using var targets = new EffectTargets { new EffectTarget(source, bounds, EffectiveScale.At(scale)) };
            using var builder = new SKImageFilterBuilder();
            using var executor = new FilterEffectExecutor(targets, builder,
                new(RenderIntent.Delivery, RenderRequestPurpose.Auxiliary)
                {
                    OutputScale = scale,
                    WorkingScale = scale,
                    MaxWorkingScale = scale,
                    DeviceGridOffset = default(Beutl.Graphics.Vector),
                    UseExecutorManagedCanvas = true,
                });
            executor.Apply(context);

            EffectTarget result = executor.CurrentTargets.Single();
            RenderTarget target = result.RenderTarget ?? throw new InvalidOperationException("The effect produced no target.");
            int left = (int)MathF.Round(result.Bounds.X * scale);
            int top = (int)MathF.Round(result.Bounds.Y * scale);
            Half[] output = MemoryMarshal.Cast<byte, Half>(target.Texture!.DownloadPixels()).ToArray();
            Vector4 At(int x, int y)
            {
                int offset = (((y - top) * target.Width) + (x - left)) * 4;
                return new((float)output[offset], (float)output[offset + 1], (float)output[offset + 2], (float)output[offset + 3]);
            }

            int start = horizontal ? left : top;
            int count = horizontal ? target.Width : target.Height;
            foreach (int empty in (int[])[0, 2])
                for (int i = start; i < start + count; i++)
                    AssertPixel(horizontal ? At(i, empty) : At(empty, i), s_clear, i);
            return Enumerable.Range(start, count).ToDictionary(i => i, i => horizontal ? At(i, 1) : At(1, i));
        });
    }

    private static void AssertLine(Dictionary<int, Vector4> actual, Dictionary<int, Vector4> expected)
        => Assert.Multiple(() =>
        {
            foreach ((int position, Vector4 value) in expected)
                AssertPixel(actual.GetValueOrDefault(position), value, position);
        });

    private static void AssertPixel(Vector4 actual, Vector4 expected, int position)
        => Assert.That(Vector4.Distance(actual, expected), Is.LessThan(0.002f), $"Pixel {position}: {actual}, expected {expected}.");
}
