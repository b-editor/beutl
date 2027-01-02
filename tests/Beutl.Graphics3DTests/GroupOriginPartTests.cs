using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;

namespace Beutl.Graphics3DTests;

// Several pictures under one effect share the center of the effect. A frame that shows little of them, as of particles that
// fell far below it, has to read only what it shows, and has to find the center where all of the pictures have it (#7001).
[TestFixture]
[NonParallelizable]
public sealed class GroupOriginPartTests
{
    private static readonly Size s_frame = new(160, 120);
    private static readonly Size s_whole = new(400, 1600);

    // What a frame needs of the picture it shows fits in a few of these, and all of the pictures do not.
    private const long FrameBytes = 260L * 220 * 8;

    private static IEnumerable<TestCaseData> Chains()
    {
        // Its bounds start between two pixels.
        yield return Case("Zoom", () => [new RadialBlur { Amount = { Value = 7 } }]);
        yield return Case("LightRays, Lens", () => [Rays(), new LensChromaticAberration { Amount = { Value = 5 } }]);
        yield return Case("LightRays, Lens past the edges", () => [Rays(), new LensChromaticAberration { Amount = { Value = 5 }, RepeatEdgePixels = { Value = false } }]);
        yield return Case("Saturate, LightRays, Lens", () => [Dull(), Rays(), new LensChromaticAberration { Amount = { Value = 5 } }]);
        yield return Case("Saturate, Bloom, LightRays, Lens", () => [Dull(), new Bloom { Radius = { Value = 6 }, Threshold = { Value = 0.25f } }, Rays(), new LensChromaticAberration { Amount = { Value = 5 } }]);
        yield return Case("LightRays, Saturate, Lens", () => [Rays(), Dull(), new LensChromaticAberration { Amount = { Value = 5 } }]);
        yield return Case("LightRays, Invert, Lens", () => [Rays(), new Invert(), new LensChromaticAberration { Amount = { Value = 5 } }]);
        yield return Case("Lens, LightRays", () => [new LensChromaticAberration { Amount = { Value = 5 } }, Rays()]);
        yield return Case("Zoom, Lens", () => [new RadialBlur { Amount = { Value = 10 } }, new LensChromaticAberration { Amount = { Value = 5 } }]);

        static TestCaseData Case(string name, Func<FilterEffect[]> effects) => new TestCaseData(effects).SetArgDisplayNames(name);
        static LightRays Rays() => new() { Length = { Value = 40 }, Threshold = { Value = 0.25f } };
        static Saturate Dull() => new() { Amount = { Value = 50 } };
    }

    [TestCaseSource(nameof(Chains))]
    public void AFrameShowsWhatTheWholeShows_AndReadsNoMoreThanItNeeds(Func<FilterEffect[]> effects)
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Bitmap whole = Render(effects(), default, s_whole).Bitmap;
            foreach (Point window in new Point[] { new(20, 20), new(120, 740), new(200, 1440) })
            {
                (Bitmap drawn, long peak) = Render(effects(), window, s_frame);
                using Bitmap part = drawn;
                Assert.Multiple(() =>
                {
                    Assert.That(Difference(part, whole, window), Is.LessThan(0.004f), $"at {window}");
                    Assert.That(peak, Is.LessThan(3 * FrameBytes), $"at {window}");
                });
            }
        });
    }

    private static (Bitmap Bitmap, long Peak) Render(FilterEffect[] effects, Point window, Size size)
    {
        var group = new FilterEffectGroup();
        foreach (FilterEffect effect in effects)
            group.Children.Add(effect);

        using var root = new TransformRenderNode(Matrix.CreateTranslation(-window.X, -window.Y), TransformOperator.Prepend);
        var node = new FilterEffectRenderNode(group.ToResource(CompositionContext.Default));
        root.AddChild(node);
        // No picture reaches the others, so a frame at one of them needs nothing of some of the rest. The last lies outside
        // every frame, and even one of its rasters takes more than all of a frame does.
        foreach (Rect bounds in new Rect[] { new(40, 40, 90, 70), new(150, 760, 100, 60), new(230, 1470, 110, 80), new(1000, 2400, 900, 900) })
        {
            var layer = new LayerRenderNode(bounds);
            layer.AddChild(new RectangleRenderNode(bounds.Deflate(10), Brushes.Resource.Orange, null));
            layer.AddChild(new RectangleRenderNode(bounds.Deflate(25), Brushes.Resource.White, null));
            node.AddChild(layer);
        }

        using var target = RenderTarget.Create((int)size.Width, (int)size.Height)!;
        using var canvas = new ImmediateCanvas(target, RenderIntent.Delivery, density: 1, logicalSize: size);
        canvas.Clear();
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Delivery,
            TargetDomain = new Rect(default, size),
            CacheOptions = RenderCacheOptions.Disabled,
            Purpose = RenderRequestPurpose.Frame,
        });
        renderer.Render(canvas);
        return (target.Snapshot(), renderer.TargetPoolStatistics.PeakLiveBytes);
    }

    private static float Difference(Bitmap part, Bitmap whole, Point window)
    {
        ReadOnlySpan<Half> a = part.GetPixelSpan<Half>();
        ReadOnlySpan<Half> b = whole.GetPixelSpan<Half>();
        float maximum = 0;
        for (int y = 0; y < part.Height; y++)
        {
            for (int x = 0; x < part.Width * 4; x++)
            {
                float expected = (float)b[((y + (int)window.Y) * whole.Width * 4) + x + ((int)window.X * 4)];
                maximum = MathF.Max(maximum, MathF.Abs((float)a[(y * part.Width * 4) + x] - expected));
            }
        }

        return maximum;
    }
}
