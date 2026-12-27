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
public sealed class PixelSortFlowTests
{
    private static readonly Vector4 s_clear = Vector4.Zero;
    // In ascending order.
    private static readonly Vector4 s_a = Gray(0.3f), s_b = Gray(0.45f), s_c = Gray(0.6f), s_d = Gray(0.75f);
    // Below the thresholds, so it stays where it is.
    private static readonly Vector4 s_anchor = Gray(0.05f);

    [TestCase(0f, new[] { "dispatch", "sort", "gather" })]
    [TestCase(8f, new[] { "dispatch", "runs", "sort", "flow" })]
    public void ApplyTo_RunsTheFlowPassesOnlyWithALength(float length, string[] expected)
    {
        using var context = new FilterEffectContext(new Rect(0, 0, 16, 16));
        using FilterEffect.Resource resource = CreateEffect(PixelSortDirection.Horizontal, PixelSortFlowSide.End, length, variation: 100)
            .ToResource(CompositionContext.Default);
        context.ApplyTransactional(resource);

        var item = (FEItem_ShaderGraph)context.GetOrderedItems().Single();
        Assert.That(item.Description.PassNames, Is.EqualTo(expected));
    }

    [TestCase(PixelSortDirection.Horizontal, PixelSortFlowSide.End, 10, 0, 34, 20)]
    [TestCase(PixelSortDirection.Horizontal, PixelSortFlowSide.Start, 6, 0, 34, 20)]
    [TestCase(PixelSortDirection.Horizontal, PixelSortFlowSide.Both, 6, 0, 38, 20)]
    [TestCase(PixelSortDirection.Vertical, PixelSortFlowSide.End, 10, 0, 30, 24)]
    [TestCase(PixelSortDirection.Vertical, PixelSortFlowSide.Start, 10, -4, 30, 24)]
    [TestCase(PixelSortDirection.Vertical, PixelSortFlowSide.Both, 10, -4, 30, 28)]
    public void Flow_GrowsTheBoundsOnlyOnItsSide(
        PixelSortDirection direction, PixelSortFlowSide side, float x, float y, float width, float height)
    {
        using var context = new FilterEffectContext(new Rect(10, 0, 30, 20));
        using FilterEffect.Resource resource = CreateEffect(direction, side, length: 4, variation: 100).ToResource(CompositionContext.Default);
        context.ApplyTransactional(resource);

        Assert.That(context.Bounds, Is.EqualTo(new Rect(x, y, width, height)));
    }

    [Test]
    public void SortedPixels_SpreadEvenlyOverTheFlow([Values] PixelSortDirection direction, [Values] bool ascending)
    {
        Vector4[] line = [s_clear, s_clear, s_c, s_a, s_d, s_b, s_clear, s_clear, s_clear, s_clear, s_clear, s_clear];
        Vector4[] order = ascending ? [s_a, s_b, s_c, s_d] : [s_d, s_c, s_b, s_a];

        AssertLine(Flow(line, PixelSortFlowSide.End, 4, direction, ascending: ascending),
            [s_clear, s_clear, .. order.SelectMany(color => new[] { color, color }), s_clear, s_clear]);
        AssertLine(Flow(line, PixelSortFlowSide.Start, 4, direction, ascending: ascending),
            [.. order.SelectMany(color => new[] { color, color }), s_clear, s_clear, s_clear, s_clear, s_clear, s_clear], from: -2);
        AssertLine(Flow(line, PixelSortFlowSide.Both, 2, direction, ascending: ascending),
            [.. order.SelectMany(color => new[] { color, color }), s_clear, s_clear, s_clear, s_clear], from: 0);
    }

    [Test]
    public void Run_FlowsOnlyWhereItTouchesTransparency()
    {
        Vector4[] line = [s_clear, s_clear, s_b, s_a, s_anchor, s_d, s_c, s_anchor, s_b, s_a, s_clear, s_clear];

        AssertLine(Flow(line, PixelSortFlowSide.Both, 2),
            [s_a, s_a, s_b, s_b, s_anchor, s_c, s_d, s_anchor, s_a, s_a, s_b, s_b]);
    }

    [Test]
    public void Flow_StopsAtSomethingOpaque()
    {
        Vector4[] line = [s_b, s_a, s_clear, s_clear, s_anchor, s_clear, s_clear, s_clear];

        // The flow spreads over 8 pixels, of which the anchor hides the rest.
        AssertLine(Flow(line, PixelSortFlowSide.End, 6), [s_a, s_a, s_a, s_a, s_anchor, s_clear, s_clear, s_clear]);
    }

    [Test]
    public void Flow_PassesBehindTranslucentPixels([Values] bool reversed)
    {
        Vector4[] line = [s_b, s_b, s_clear, s_anchor * 0.5f, s_clear, s_clear, s_clear];
        Vector4[] expected = [s_b, s_b, s_b, (s_anchor + s_b) * 0.5f, s_b, s_clear, s_clear];
        if (reversed)
        {
            Array.Reverse(line);
            Array.Reverse(expected);
        }

        AssertLine(Flow(line, reversed ? PixelSortFlowSide.Start : PixelSortFlowSide.End, 3), expected);
    }

    [TestCase(PixelSortFlowSide.End, 2.9f, false)]
    [TestCase(PixelSortFlowSide.End, 3f, true)]
    [TestCase(PixelSortFlowSide.Start, 3f, true)]
    [TestCase(PixelSortFlowSide.Both, 1.4f, false)]
    [TestCase(PixelSortFlowSide.Both, 1.5f, true)]
    public void RunsThatTheFlowJoins_AreSortedAsOne(PixelSortFlowSide side, float length, bool joined)
    {
        Vector4[] line = [s_anchor, s_d, s_c, s_clear, s_clear, s_clear, s_b, s_a, s_anchor];

        Dictionary<int, Vector4> actual = Flow(line, side, length);

        Assert.Multiple(() =>
        {
            AssertPixel(actual[1], joined ? s_a : s_c, 1);
            AssertPixel(actual[7], joined ? s_d : s_b, 7);
            Assert.That(Enumerable.Range(3, 3).Min(i => actual[i].W), joined ? Is.GreaterThan(0.99f) : Is.LessThan(0.95f));
        });
    }

    [Test]
    public void ShortRunsThatTheFlowJoins_KeepAllTheirColors()
    {
        Vector4[] line = [s_c, s_clear, s_a, s_clear, s_b, s_anchor];

        AssertLine(Flow(line, PixelSortFlowSide.End, 1), [s_a, s_a, s_b, s_c, s_c, s_anchor]);
        AssertLine(Flow(line, PixelSortFlowSide.End, 1, ascending: false), [s_c, s_c, s_b, s_a, s_a, s_anchor]);
    }

    [Test]
    public void AntialiasedPixel_IsSortedByItsOwnColor()
    {
        // Premultiplied, the first pixel is the darkest of the three.
        Vector4[] line = [s_d * 0.4f, s_b, s_a, s_clear, s_clear, s_clear, s_clear];

        AssertLine(Flow(line, PixelSortFlowSide.End, 3), [s_a * 0.4f, s_a, s_b, s_b, s_d, s_d, s_clear]);
    }

    [Test]
    public void TransparentPixels_AreNotSortedAsBlack()
    {
        Vector4[] line = [s_clear, s_b, s_a, s_clear, s_clear, s_clear, s_c, s_clear];

        AssertLine(Flow(line, PixelSortFlowSide.End, 1, thresholdMin: 0), [s_clear, s_a, s_b, s_b, s_clear, s_clear, s_c, s_c]);
    }

    [Test]
    public void SoftEdge_MovesOutWithTheFlow([Values] bool reversed)
    {
        // The edge repeats a step, as one that was scaled up does.
        Vector4[] line = [s_b, s_b, s_b * 0.8f, s_b * 0.4f, s_b * 0.4f, s_b * 0.1f, s_clear, s_clear, s_clear, s_clear];
        Vector4[] expected = [s_b, s_b, s_b, s_b, s_b, s_b * 0.8f, s_b * 0.4f, s_b * 0.4f, s_b * 0.1f, s_clear];
        if (reversed)
        {
            Array.Reverse(line);
            Array.Reverse(expected);
        }

        AssertLine(Flow(line, reversed ? PixelSortFlowSide.Start : PixelSortFlowSide.End, 3), expected);
    }

    [Test]
    public void SoftEdgesBetweenJoinedRuns_AreFilled([Values] PixelSortFlowSide side)
    {
        Vector4[] line = [s_anchor, s_b, s_b * 0.6f, s_b * 0.2f, s_clear, s_b * 0.3f, s_b, s_anchor];

        AssertLine(Flow(line, side, 20), [s_anchor, s_b, s_b, s_b, s_b, s_b, s_b, s_anchor]);
        if (side == PixelSortFlowSide.End)
            AssertLine(Flow(line, side, 1), [s_anchor, s_b, s_b, s_b * 0.6f, s_b * 0.2f, s_b * 0.3f, s_b, s_anchor]);
    }

    [Test]
    public void FaintRun_LetsAStrongerOneThroughAsFarAsItFlows([Values] bool reversed)
    {
        Vector4[] line = [s_b, s_b, s_clear, s_b * 0.2f, s_b * 0.3f, s_clear, s_clear, s_clear, s_clear];
        Vector4[] expected = [s_b, s_b, s_b, s_b, s_b * 0.3f, s_b * 0.3f, s_b * 0.3f, s_clear, s_clear];
        if (reversed)
        {
            Array.Reverse(line);
            Array.Reverse(expected);
        }

        AssertLine(Flow(line, reversed ? PixelSortFlowSide.Start : PixelSortFlowSide.End, 2), expected);
    }

    [Test]
    public void UnevenTranslucentRun_KeepsItsAlpha([Values] PixelSortFlowSide side)
    {
        Vector4[] line = [s_b * 0.5f, s_b * 0.4f, s_b * 0.5f, s_b * 0.45f, s_b * 0.5f];

        Dictionary<int, Vector4> actual = Flow(line, side, 2);

        AssertLine(actual, line);
        AssertPixel(actual.GetValueOrDefault(6), side == PixelSortFlowSide.Start ? s_clear : s_b * 0.5f, 6);
        AssertPixel(actual.GetValueOrDefault(-2), side == PixelSortFlowSide.End ? s_clear : s_b * 0.5f, -2);
    }

    [Test]
    public void TranslucentDipInAnOpaqueRun_IsFilledAsFarAsItFlows([Values] bool reversed)
    {
        Vector4[] line = [s_anchor, s_b, s_b * 0.4f, s_b * 0.6f, s_b, s_b * 0.5f, s_b * 0.5f, s_b * 0.5f, s_b * 0.5f, s_b, s_anchor];
        Vector4[] expected = [s_anchor, s_b, s_b, s_b, s_b, s_b, s_b, s_b * 0.5f, s_b * 0.5f, s_b, s_anchor];
        if (reversed)
        {
            Array.Reverse(line);
            Array.Reverse(expected);
        }

        AssertLine(Flow(line, reversed ? PixelSortFlowSide.Start : PixelSortFlowSide.End, 2), expected);
    }

    [Test]
    public void Length_CoversPartOfTheLastPixel()
        => AssertLine(Flow([s_b, s_clear, s_clear, s_clear], PixelSortFlowSide.End, 1.25f), [s_b, s_b, s_b * 0.25f, s_clear]);

    [Test]
    public void Length_IsMeasuredInLogicalPixels()
        => AssertLine(Flow([s_b, s_b, .. Enumerable.Repeat(s_clear, 10)], PixelSortFlowSide.End, 3, scale: 2),
            [.. Enumerable.Repeat(s_b, 8), .. Enumerable.Repeat(s_clear, 4)]);

    [Test]
    public void Decay_FadesTheFlowTowardItsFarEnd()
    {
        AssertLine(Flow([s_b], PixelSortFlowSide.End, 4, decay: 100),
            [s_b, s_b * (0.75f * 0.75f), s_b * (0.5f * 0.5f), s_b * (0.25f * 0.25f), s_clear]);
        AssertLine(Flow([s_b], PixelSortFlowSide.End, 4, decay: 50),
            [s_b, s_b * (0.875f * 0.875f), s_b * (0.75f * 0.75f), s_b * (0.625f * 0.625f), s_b * (0.5f * 0.5f)]);
    }

    [Test]
    public void TransparentPicture_StaysTransparent()
        => AssertLine(Flow([s_clear, s_clear, s_clear], PixelSortFlowSide.Both, 5), [.. Enumerable.Repeat(s_clear, 13)], from: -5);

    // A scanline too long to sort in shared memory is sorted in an image.
    [TestCase(300)]
    [TestCase(5000)]
    public void LongRuns_SpreadInOrder(int length)
    {
        var random = new Random(1);
        // Few enough values that a half float tells them apart.
        float[] values = [.. Enumerable.Range(0, length).Select(_ => 0.3f + (random.Next(200) / 400f))];
        int gap = length / 3;
        Vector4[] line = [.. values.Take(gap).Select(Gray), .. Enumerable.Repeat(s_clear, 100), .. values.Skip(gap).Select(Gray)];

        Dictionary<int, Vector4> actual = Flow(line, PixelSortFlowSide.End, 200);

        Array.Sort(values);
        AssertLine(actual, [.. Enumerable.Range(0, length + 300).Select(i => Gray(values[(int)((i + 0.5f) * length / (length + 300))]))],
            tolerance: 0.006f);
    }

    [Test]
    public void Variation_GivesEachBandALengthOfItsOwn()
    {
        int[] even = MeasureLengths(variation: 0, thickness: 8, smoothness: 0, seed: 0);
        int[] bands = MeasureLengths(variation: 100, thickness: 8, smoothness: 0, seed: 0);
        int[] lines = MeasureLengths(variation: 100, thickness: 1, smoothness: 0, seed: 0);
        int[] smooth = MeasureLengths(variation: 100, thickness: 8, smoothness: 100, seed: 0);
        int[] other = MeasureLengths(variation: 100, thickness: 8, smoothness: 0, seed: 1);

        static int Changes(int[] lengths) => lengths.Zip(lengths.Skip(1)).Count(pair => pair.First != pair.Second);
        static int LargestStep(int[] lengths) => lengths.Zip(lengths.Skip(1)).Max(pair => Math.Abs(pair.First - pair.Second));
        Assert.Multiple(() =>
        {
            Assert.That(even, Is.All.EqualTo(400));
            Assert.That(bands.Max(), Is.InRange(200, 400));
            Assert.That(bands.Min(), Is.LessThan(40));
            Assert.That(Changes(bands), Is.InRange(16, 30), "200 lines hold about 25 bands of 8.");
            Assert.That(Changes(lines), Is.GreaterThan(150));
            Assert.That(LargestStep(smooth), Is.LessThan(LargestStep(bands) / 2));
            Assert.That(other, Is.Not.EqualTo(bands));
        });
    }

    [Test]
    public void Bands_KeepTheirPlaceAtAnotherScale()
    {
        int[] full = MeasureLengths(variation: 100, thickness: 8, smoothness: 0, seed: 3);
        int[] doubled = MeasureLengths(variation: 100, thickness: 8, smoothness: 0, seed: 3, scale: 2);

        int same = full.Where((length, line) => Math.Abs((length * 2) - doubled[line * 2]) <= 2).Count();
        Assert.That(same, Is.GreaterThan(170), "Only the lines at the border of a band may differ.");
    }

    // The flow of each line of a plain rectangle, in pixels of the output.
    private static int[] MeasureLengths(float variation, float thickness, float smoothness, int seed, float scale = 1)
    {
        VulkanTestEnvironment.EnsureAvailable();
        return VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var shape = new RectShape
            {
                AlignmentX = { Value = AlignmentX.Left },
                AlignmentY = { Value = AlignmentY.Top },
                Width = { Value = 20 },
                Height = { Value = 200 },
            };
            shape.Fill.Value = new SolidColorBrush(Colors.Gray);
            PixelSortEffect effect = CreateEffect(PixelSortDirection.Horizontal, PixelSortFlowSide.End, length: 400, variation);
            effect.ThresholdMin.Value = 0;
            effect.FlowBandThickness.Value = thickness;
            effect.FlowSmoothness.Value = smoothness;
            effect.FlowSeed.Value = seed;
            shape.FilterEffect.Value = effect;
            using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);
            using Bitmap bitmap = GoldenImageHarness.RenderAtScale(resource, new PixelSize(500, 200), scale, clearColor: Colors.Transparent);

            var lengths = new int[bitmap.Height];
            for (int y = 0; y < lengths.Length; y++)
            {
                ReadOnlySpan<Half> row = MemoryMarshal.Cast<byte, Half>(bitmap.GetRow(y));
                int covered = 0;
                while (covered < bitmap.Width && (float)row[(covered * 4) + 3] >= 0.5f)
                    covered++;
                lengths[y] = covered - (int)(20 * scale);
            }
            return lengths;
        });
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
            shape.FilterEffect.Value = CreateEffect(direction, PixelSortFlowSide.Both, length: 600, variation: 100);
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
                Assert.That(covered, Is.GreaterThan(4000), "The flow has to reach the region.");
                Assert.That(difference, Is.Zero);
            });
        });
    }

    private static Vector4 Gray(float value) => new(value, value, value, 1);

    private static PixelSortEffect CreateEffect(PixelSortDirection direction, PixelSortFlowSide side, float length, float variation)
    {
        var effect = new PixelSortEffect();
        effect.Direction.Value = direction;
        effect.FlowSide.Value = side;
        effect.FlowLength.Value = length;
        effect.FlowVariation.Value = variation;
        return effect;
    }

    // Applies the effect to a picture of several scanlines, of which only the middle one holds the line, and returns that
    // scanline by position in the picture. Every line flows by the full length.
    private static Dictionary<int, Vector4> Flow(Vector4[] line, PixelSortFlowSide side, float length,
        PixelSortDirection direction = PixelSortDirection.Horizontal, float decay = 0, bool ascending = true, float thresholdMin = 20,
        float thresholdMax = 100, float scale = 1)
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

            PixelSortEffect effect = CreateEffect(direction, side, length, variation: 0);
            effect.FlowDecay.Value = decay;
            effect.Ascending.Value = ascending;
            effect.ThresholdMin.Value = thresholdMin;
            effect.ThresholdMax.Value = thresholdMax;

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
            int left = (int)MathF.Floor(result.Bounds.X * scale);
            int top = (int)MathF.Floor(result.Bounds.Y * scale);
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

    private static void AssertLine(Dictionary<int, Vector4> actual, Vector4[] expected, int from = 0, float tolerance = 0.002f)
        => Assert.Multiple(() =>
        {
            for (int i = 0; i < expected.Length; i++)
                AssertPixel(actual.GetValueOrDefault(from + i), expected[i], from + i, tolerance);
        });

    private static void AssertPixel(Vector4 actual, Vector4 expected, int position, float tolerance = 0.002f)
        => Assert.That(Vector4.Distance(actual, expected), Is.LessThan(tolerance), $"Pixel {position}: {actual}, expected {expected}.");
}
