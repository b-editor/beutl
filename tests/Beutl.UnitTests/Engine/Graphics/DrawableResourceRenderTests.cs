using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Graphics;

[TestFixture]
public sealed class DrawableResourceRenderTests
{
    [Test]
    public void RenderingAnAttachedDrawableResource_RecordsItsFragment()
    {
        var shape = new RectShape
        {
            Width = { Value = 40 },
            Height = { Value = 30 },
            Fill = { Value = Brushes.White },
        };
        using Drawable.Resource attached = shape.ToResource(CompositionContext.Default);
        using var node = new DrawableRenderNode(attached);
        using (var context = new GraphicsContext2D(node, new Size(64, 64)))
        {
            attached.Render(context);
        }

        using var renderer = new RenderNodeRenderer(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            }
        );
        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.That(rasterization.Bitmap, Is.Not.Null);
    }
}
