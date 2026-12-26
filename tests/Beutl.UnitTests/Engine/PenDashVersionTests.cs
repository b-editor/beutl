using Beutl.Collections;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine;

// The list editor writes a dash into the list a pen's DashArray holds (ListItemAccessorImpl<T>.SetValue), which leaves
// the list the reconcile compares as it was. The pen's version still has to move, or every stroke cached by it keeps the
// old dashes (#5503).
[NonParallelizable]
[TestFixture]
public sealed class PenDashVersionTests
{
    private const int Size = 64;

    private static Pen DashedPen(params float[] dashes)
    {
        var pen = new Pen();
        pen.Thickness.Value = 4;
        pen.Brush.Value = Brushes.Red;
        pen.DashArray.Value = new CoreList<float>(dashes);
        return pen;
    }

    private static void Reconcile(EngineObject.Resource resource, EngineObject original)
    {
        bool versionBumped = false;
        resource.Reconcile(original, CompositionContext.Default, ref versionBumped);
    }

    [Test]
    public void A_dash_changed_in_place_moves_the_pen_version_once()
    {
        Pen pen = DashedPen(2, 2);
        using var resource = (Pen.Resource)pen.ToResource(CompositionContext.Default);
        int created = resource.Version;
        Reconcile(resource, pen);
        int unchanged = resource.Version;

        pen.DashArray.Value![0] = 8;
        Reconcile(resource, pen);
        int changed = resource.Version;
        Reconcile(resource, pen);

        Assert.Multiple(() =>
        {
            Assert.That(unchanged, Is.EqualTo(created), "a reconcile that changed nothing moved the version");
            Assert.That(changed, Is.Not.EqualTo(unchanged), "a dash changed in place left the version");
            Assert.That(resource.Version, Is.EqualTo(changed), "the next reconcile moved the version again");
        });
    }

    [Test]
    public void Adding_and_clearing_dashes_in_place_move_the_pen_version()
    {
        Pen pen = DashedPen(2, 2);
        using var resource = (Pen.Resource)pen.ToResource(CompositionContext.Default);
        int created = resource.Version;

        pen.DashArray.Value!.Add(4);
        Reconcile(resource, pen);
        int added = resource.Version;
        pen.DashArray.Value.Clear();
        Reconcile(resource, pen);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.Not.EqualTo(created), "an added dash left the version");
            Assert.That(resource.Version, Is.Not.EqualTo(added), "clearing the dashes left the version");
        });
    }

    private static RectShape Outlined(Pen pen) =>
        new()
        {
            Width = { Value = 40 },
            Height = { Value = 24 },
            Pen = { Value = pen },
            Transform = { Value = new TranslateTransform(12, 20) },
        };

    private static void Render(Renderer renderer, Drawable.Resource resource) =>
        renderer.Render(
            new CompositionFrame(
                [resource],
                new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
                new PixelSize(Size, Size),
                null
            )
        );

    [TestCase(false, TestName = "A_shape_stroke_follows_a_dash_changed_in_place_as_an_export_renders")]
    [TestCase(true, TestName = "A_shape_stroke_follows_a_dash_changed_in_place_with_the_render_cache")]
    public void A_shape_stroke_follows_a_dash_changed_in_place(bool cacheEnabled)
    {
        Pen pen = DashedPen(2, 2);
        RectShape shape = Outlined(pen);
        using var resource = (Drawable.Resource)shape.ToResource(CompositionContext.Default);

        Bitmap changed = RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(Size, Size);
            // The renderer's default keeps the cache off. With it on, as the preview has it, nothing may serve the old
            // stroke either. A shape's geometry lies under its drawable's transform, which keeps it out of the cache
            // itself, so there is no hit to invalidate here.
            renderer.CacheOptions = cacheEnabled ? RenderCacheOptions.Enabled : RenderCacheOptions.Disabled;
            for (int frame = 0; frame < 4; frame++)
                Render(renderer, resource);

            pen.DashArray.Value![0] = 8;
            Reconcile(resource, shape);
            Render(renderer, resource);
            return renderer.Snapshot();
        });

        using var freshResource = (Drawable.Resource)Outlined(DashedPen(8, 2)).ToResource(CompositionContext.Default);
        using (changed)
        using (
            Bitmap expected = RenderThread.Dispatcher.Invoke(() =>
            {
                using Renderer renderer = RendererTestSupport.CreateCpuRenderer(Size, Size);
                renderer.CacheOptions = RenderCacheOptions.Disabled;
                Render(renderer, freshResource);
                return renderer.Snapshot();
            })
        )
        {
            GoldenImageHarness.AssertByteIdentical(expected, changed, "the new dashes", requireVisibleContent: true);
        }
    }
}
