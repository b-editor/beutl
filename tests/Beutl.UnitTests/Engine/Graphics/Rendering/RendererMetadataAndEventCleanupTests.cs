using System.Reflection;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Threading;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
public sealed class RendererMetadataAndEventCleanupTests
{
    private static int GetDetachedSubscriberCount(Hierarchical target)
    {
        FieldInfo? field = typeof(Hierarchical).GetField(
            "DetachedFromHierarchy",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null, "Hierarchical.DetachedFromHierarchy backing field must exist");
        return field!.GetValue(target) is Delegate del ? del.GetInvocationList().Length : 0;
    }

    [Test]
    public void ClearAllCaches_And_Dispose_Unsubscribe_DetachedFromHierarchy_Without_Accumulating()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        try
        {
            var rect = new RectShape
            {
                Width = { Value = 64 },
                Height = { Value = 32 },
                AlignmentX = { Value = AlignmentX.Left },
                AlignmentY = { Value = AlignmentY.Top },
                Fill = { Value = Brushes.White },
            };
            using var resource = rect.ToResource(new CompositionContext(MediaTime.Zero));
            var frame = new CompositionFrame([resource], default, new PixelSize(128, 128), null);
            var surface = new CpuRenderTarget(new PixelSize(128, 128));
            using var renderer = new Renderer(128, 128, RenderIntent.Preview, 1f, float.PositiveInfinity, surface, dispatcher);

            dispatcher.Invoke(() =>
            {
                renderer.Render(frame);
                Assert.That(GetDetachedSubscriberCount(rect), Is.EqualTo(1));

                Rect? boundary = renderer.GetBoundary(rect);
                Assert.That(boundary, Is.Not.Null);
                Assert.That(boundary!.Value.Width, Is.EqualTo(64).Within(0.01f));
                Assert.That(boundary.Value.Height, Is.EqualTo(32).Within(0.01f));
                Assert.That(renderer.HitTest(frame, new Point(10, 10)), Is.SameAs(rect));
                Assert.That(renderer.HitTest(frame, new Point(100, 100)), Is.Null);
            });

            for (int i = 0; i < 5; i++)
            {
                renderer.ClearAllCaches();
                Assert.That(GetDetachedSubscriberCount(rect), Is.Zero, $"Iteration {i}: ClearAllCaches must unsubscribe DetachedFromHierarchy");

                dispatcher.Invoke(() =>
                {
                    renderer.Render(frame);
                    Assert.That(GetDetachedSubscriberCount(rect), Is.EqualTo(1), $"Iteration {i}: Re-rendering must attach exactly one handler");
                });
            }

            renderer.Dispose();
            Assert.That(GetDetachedSubscriberCount(rect), Is.Zero, "Dispose must unsubscribe DetachedFromHierarchy");
        }
        finally
        {
            dispatcher.Shutdown();
        }
    }

    [Test]
    public void Static_Measure_And_HitTest_Match_Instance_Results()
    {
        var bounds = new Rect(10, 20, 40, 30);
        using RenderNode root = ScaleRecordingTestHelper.Source(EffectiveScale.At(1), bounds);
        var request = new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 100, 100),
            OutputScale = 1,
            MaxWorkingScale = 1,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            Purpose = RenderRequestPurpose.Auxiliary,
        };

        using var instance = new RenderNodeRenderer(root, request, new CpuRenderTargetFactory());

        RenderNodeMeasurement staticMeasurement = RenderNodeRenderer.Measure(root, request);
        RenderNodeMeasurement instanceMeasurement = instance.Measure();
        bool staticInside = RenderNodeRenderer.HitTest(root, new Point(25, 35), request);
        bool instanceInside = instance.HitTest(new Point(25, 35));
        bool staticOutside = RenderNodeRenderer.HitTest(root, new Point(2, 2), request);
        bool instanceOutside = instance.HitTest(new Point(2, 2));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(staticMeasurement.QueryBounds, Is.EqualTo(instanceMeasurement.QueryBounds));
            Assert.That(staticMeasurement.HasFragments, Is.EqualTo(instanceMeasurement.HasFragments));
            Assert.That(staticMeasurement.HasUnknownEffectBounds, Is.EqualTo(instanceMeasurement.HasUnknownEffectBounds));
            Assert.That(staticInside, Is.EqualTo(instanceInside));
            Assert.That(staticOutside, Is.EqualTo(instanceOutside));
        }
    }
}
