using System.Collections.Immutable;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
public sealed class FilterEffectCropTests
{
    private static readonly Rect s_sourceBounds = new(24, 20, 40, 32);
    private static readonly Rect s_crop = new(28, 24, 18, 13);

    [Test]
    public void Decal_ShrinksTheBoundsToTheCrop()
    {
        using var context = new FilterEffectContext(s_sourceBounds);

        context.Crop(new Rect(30, 10, 20, 30));

        Assert.Multiple(() =>
        {
            Assert.That(context.CountItems(), Is.EqualTo(1));
            Assert.That(context.Bounds, Is.EqualTo(new Rect(30, 20, 20, 20)));
        });
    }

    [TestCase(GradientSpreadMethod.Pad)]
    [TestCase(GradientSpreadMethod.Repeat)]
    [TestCase(GradientSpreadMethod.Reflect)]
    public void Tiling_FillsTheBoundsTheOutputAlreadyHad(GradientSpreadMethod spreadMethod)
    {
        using var context = new FilterEffectContext(s_sourceBounds);

        context.Crop(s_crop, spreadMethod);

        Assert.That(context.Bounds, Is.EqualTo(s_sourceBounds));
    }

    [Test]
    public void NegativeExtent_CropsTheNormalizedRect()
    {
        using var context = new FilterEffectContext(s_sourceBounds);

        context.Crop(new Rect(s_crop.Right, s_crop.Bottom, -s_crop.Width, -s_crop.Height));

        Assert.That(context.Bounds, Is.EqualTo(s_crop));
    }

    [TestCase(GradientSpreadMethod.Decal)]
    [TestCase(GradientSpreadMethod.Repeat)]
    public void EmptyCrop_RendersNothing(GradientSpreadMethod spreadMethod)
    {
        using FilterEffectRenderNode node = CreateCropFilter(new Rect(30, 26, 0, 8), spreadMethod);
        node.AddChild(CreateSource());
        using RenderNodeRenderer renderer = CreateRenderer(node);

        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.That(result.IsEmpty, Is.True);
    }

    [TestCase(GradientSpreadMethod.Decal)]
    [TestCase(GradientSpreadMethod.Repeat)]
    public void EmptyCrop_StaysEmptyThroughFiltersThatGrowBounds(GradientSpreadMethod spreadMethod)
    {
        using var context = new FilterEffectContext(s_sourceBounds);

        context.Crop(new Rect(30, 26, 0, 8), spreadMethod);
        context.Blur(new Size(4, 4));
        context.DropShadow(new Point(6, 6), new Size(2, 2), Colors.Black);
        context.Dilate(3, 3);

        Assert.That(context.Bounds.IsEmpty, Is.True);
    }

    [Test]
    public void DecalCropMissingTheOutput_StaysEmptyThroughADropShadow()
    {
        using var context = new FilterEffectContext(s_sourceBounds);

        context.Crop(new Rect(100, 100, 10, 10));
        context.DropShadowOnly(new Point(4, 4), new Size(3, 3), Colors.Black);

        Assert.That(context.Bounds.IsEmpty, Is.True);
    }

    [TestCase(GradientSpreadMethod.Decal)]
    [TestCase(GradientSpreadMethod.Repeat)]
    public void EmptyCropFollowedByABlur_RendersNothing(GradientSpreadMethod spreadMethod)
    {
        using FilterEffectRenderNode node = CreateCropFilter(new Rect(30, 26, 0, 8), spreadMethod, new Size(4, 4));
        node.AddChild(CreateSource());
        using RenderNodeRenderer renderer = CreateRenderer(node);

        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.That(result.IsEmpty, Is.True);
    }

    [TestCase(GradientSpreadMethod.Decal)]
    [TestCase(GradientSpreadMethod.Repeat)]
    public void EmptyCrop_BuildsAFilterThatDrawsNothing(GradientSpreadMethod spreadMethod)
    {
        using var context = new FilterEffectContext(s_sourceBounds);
        context.Crop(new Rect(30, 26, 0, 8), spreadMethod);
        using var builder = new SKImageFilterBuilder();
        foreach (IFEItem item in context.GetOrderedItems())
        {
            ((IFEItem_Skia)item).AcceptsDirect(builder);
        }

        // A builder left without a filter draws its source unchanged, which is not a crop to nothing.
        SKImageFilter? filter = builder.GetFilter();
        Assert.That(filter, Is.Not.Null);

        using var surface = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var paint = new SKPaint { ImageFilter = filter })
        {
            surface.Canvas.SaveLayer(paint);
            surface.Canvas.Clear(SKColors.White);
            surface.Canvas.Restore();
        }

        using SKImage image = surface.Snapshot();
        using SKBitmap bitmap = SKBitmap.FromImage(image);
        Assert.That(bitmap.Pixels.Select(pixel => pixel.Alpha), Has.All.Zero);
    }

    [TestCase(GradientSpreadMethod.Decal)]
    [TestCase(GradientSpreadMethod.Pad)]
    [TestCase(GradientSpreadMethod.Repeat)]
    [TestCase(GradientSpreadMethod.Reflect)]
    public void Crop_ReplaysDirectlyWithTheNestedSkiaCropPixels(GradientSpreadMethod spreadMethod)
    {
        using FilterEffectRenderNode node = CreateCropFilter(s_crop, spreadMethod);
        node.AddChild(CreateSource());
        using RenderNodeRenderer renderer = CreateRenderer(node);
        Rect expectedBounds = spreadMethod == GradientSpreadMethod.Decal ? s_crop : s_sourceBounds;

        using RenderNodeRasterization actual = renderer.Rasterize();
        using Bitmap expected = RenderNestedSkiaReference(expectedBounds, spreadMethod);

        Assert.Multiple(() =>
        {
            Assert.That(actual.Bounds, Is.EqualTo(expectedBounds));
            Assert.That(actual.Bitmap, Is.Not.Null);
            Assert.That(actual.Bitmap!.Width, Is.EqualTo(expected.Width));
            Assert.That(actual.Bitmap.Height, Is.EqualTo(expected.Height));
            Assert.That(
                actual.Bitmap.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()),
                Is.True,
                "Direct replay must be byte-identical to drawing the source under the same Skia crop filter."
            );
            Assert.That(
                renderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.Zero,
                "A crop is a pure Skia filter, so it replays into the destination without an intermediate target."
            );
        });
    }

    [Test]
    public void Repeat_TilesTheCropAcrossTheBounds()
    {
        using FilterEffectRenderNode node = CreateCropFilter(s_crop, GradientSpreadMethod.Repeat);
        node.AddChild(CreateSource());
        using RenderNodeRenderer renderer = CreateRenderer(node);

        using RenderNodeRasterization result = renderer.Rasterize();

        Bitmap bitmap = result.Bitmap ?? throw new AssertionException("The crop rendered no bitmap.");
        ReadOnlySpan<ushort> pixels = bitmap.GetPixelSpan<ushort>();
        int period = (int)s_crop.Width;
        // Without these a narrow or blank result would repeat trivially.
        Assert.That(bitmap.Width, Is.EqualTo((int)s_sourceBounds.Width));
        Assert.That(pixels.ToArray(), Has.Some.Not.Zero);
        int mismatches = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x + period < bitmap.Width; x++)
            {
                if (
                    !pixels
                        .Slice(((y * bitmap.Width) + x) * 4, 4)
                        .SequenceEqual(pixels.Slice(((y * bitmap.Width) + x + period) * 4, 4))
                )
                {
                    mismatches++;
                }
            }
        }

        Assert.That(mismatches, Is.Zero, "every pixel must repeat one crop width further along the row");
    }

    [Test]
    public void Decal_SubRegionRequest_ReadsOnlyTheCropInsideTheRegion()
    {
        var sourceBounds = new Rect(0, 0, 400, 400);
        var crop = new Rect(100, 100, 100, 100);
        var observed = new List<Rect>();
        using FilterEffectRenderNode filter = CreateCropFilter(crop, GradientSpreadMethod.Decal);
        filter.AddChild(
            ScaleRecordingTestHelper.Source(EffectiveScale.At(1), sourceBounds, session =>
                observed.Add(session.OutputPlacement.LogicalBounds)
            )
        );
        using RenderNodeRenderer renderer = CreateRenderer(filter, requestedRegion: new Rect(150, 150, 200, 200));

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.That(observed, Is.EqualTo(new[] { new Rect(150, 150, 50, 50) }));
    }

    [Test]
    public void Repeat_SubRegionRequest_ReadsTheWholeCrop()
    {
        var sourceBounds = new Rect(0, 0, 400, 400);
        var crop = new Rect(100, 100, 100, 100);
        var observed = new List<Rect>();
        using FilterEffectRenderNode filter = CreateCropFilter(crop, GradientSpreadMethod.Repeat);
        filter.AddChild(
            ScaleRecordingTestHelper.Source(EffectiveScale.At(1), sourceBounds, session =>
                observed.Add(session.OutputPlacement.LogicalBounds)
            )
        );
        using RenderNodeRenderer renderer = CreateRenderer(filter, requestedRegion: new Rect(0, 0, 50, 50));

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        // A tile anywhere in the output reads from anywhere in the crop.
        Assert.That(observed, Is.EqualTo(new[] { crop }));
    }

    // A group hands the effect one input per child, and the crop treats them as one picture, as it treats one input that
    // holds them all (#4076, #4088): a tiling mode repeats what it keeps of all of them, across all of them. The crop cuts
    // across the red and blue halves of the first input and misses the green second one.
    [TestCase(GradientSpreadMethod.Decal)]
    [TestCase(GradientSpreadMethod.Pad)]
    [TestCase(GradientSpreadMethod.Repeat)]
    [TestCase(GradientSpreadMethod.Reflect)]
    public void Crop_cuts_several_inputs_as_one_picture(GradientSpreadMethod spreadMethod)
    {
        var one = RasterizeCrop(CreateCropFilter(s_crop, spreadMethod), new PiecesNode(s_pieces));
        var several = RasterizeCrop(
            CreateCropFilter(s_crop, spreadMethod),
            [.. s_pieces.Select(static piece => new PiecesNode([piece]))]
        );

        AssertDrawsTheSame(one, several);
    }

    // A color filter has no direct replay, so even one input runs through the effect executor, where tiles reach only as far
    // as the input it gets. The input has to arrive whole for them to fill it (#4088).
    [TestCase(GradientSpreadMethod.Pad)]
    [TestCase(GradientSpreadMethod.Repeat)]
    [TestCase(GradientSpreadMethod.Reflect)]
    public void A_tiling_crop_after_a_color_filter_fills_its_input(GradientSpreadMethod spreadMethod)
    {
        using Brush.Resource gradient = CreateGradient();
        (Rect bounds, byte[][] rows) = RasterizeCrop(
            CreateCropFilter(s_crop, spreadMethod, lumaFirst: true),
            new RectangleRenderNode(s_sourceBounds, gradient, null)
        );

        int empty = 0;
        for (int y = 0; y < rows.Length; y++)
        {
            for (int x = 0; x < rows[y].Length / 4; x++)
            {
                if (
                    s_sourceBounds.Contains(new Point(bounds.X + x + 0.5f, bounds.Y + y + 0.5f))
                    && rows[y][(x * 4) + 3] == 0
                )
                    empty++;
            }
        }

        Assert.That(empty, Is.Zero, $"pixels of the input the tiles left empty; bounds {bounds}");
    }

    // A custom effect before the crop keeps a single input off the direct path, and leaves its target with a frame of its
    // own. Away from the origin, the crop has to cut it where it cuts the input alone.
    [TestCase(GradientSpreadMethod.Decal)]
    [TestCase(GradientSpreadMethod.Repeat)]
    public void Crop_after_a_custom_effect_cuts_where_it_cuts_alone(GradientSpreadMethod spreadMethod)
    {
        var offset = new Vector(200, 100);
        Rect source = s_sourceBounds.Translate(offset),
            crop = s_crop.Translate(offset);
        using Brush.Resource gradient = CreateGradient();
        var alone = RasterizeCrop(
            CreateCropFilter(crop, spreadMethod),
            new RectangleRenderNode(source, gradient, null)
        );
        var after = RasterizeCrop(
            CreateCropFilter(crop, spreadMethod, customFirst: true),
            new RectangleRenderNode(source, gradient, null)
        );

        AssertDrawsTheSame(alone, after);
    }

    private static readonly ImmutableArray<(Rect Rect, Color Color)> s_pieces =
    [
        (new Rect(24, 20, 20, 32), Colors.Red),
        (new Rect(44, 20, 20, 32), Colors.Blue),
        (new Rect(72, 20, 40, 32), Colors.Green),
    ];

    // A rectangle on whole pixels, so that drawing it straight and drawing what it rasterized to agree, with a colour
    // that changes in both directions, so that a crop off by a pixel shows.
    private static Brush.Resource CreateGradient()
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = { Value = new RelativePoint(0, 0, RelativeUnit.Relative) },
            EndPoint = { Value = new RelativePoint(1, 1, RelativeUnit.Relative) },
        };
        gradient.GradientStops.Add(new GradientStop(Colors.Red, 0));
        gradient.GradientStops.Add(new GradientStop(Colors.Blue, 1));
        return (Brush.Resource)gradient.ToResource(CompositionContext.Default);
    }

    // The bounds and linear premultiplied BGRA bytes, one array per row.
    private static (Rect Bounds, byte[][] Rows) RasterizeCrop(FilterEffectRenderNode node, params RenderNode[] sources)
    {
        using (node)
        {
            foreach (RenderNode source in sources)
                node.AddChild(source);
            using RenderNodeRenderer renderer = CreateRenderer(node);
            using RenderNodeRasterization rasterization = renderer.Rasterize();
            Bitmap bitmap = rasterization.Bitmap ?? throw new AssertionException("The crop rendered no bitmap.");
            using Bitmap bytes = bitmap.Convert(
                BitmapColorType.Bgra8888,
                BitmapAlphaType.Premul,
                BitmapColorSpace.LinearSrgb
            );
            return (
                rasterization.Bounds,
                [.. Enumerable.Range(0, bytes.Height).Select(y => bytes.GetRow(y).ToArray())]
            );
        }
    }

    // Asserts that actual draws what expected draws, within rounding, over both of their bounds, with a pixel outside either
    // counting as transparent; only inside within when it is given. A result that lost part of the crop fails too.
    private static void AssertDrawsTheSame(
        (Rect Bounds, byte[][] Rows) expected,
        (Rect Bounds, byte[][] Rows) actual,
        Rect? within = null
    )
    {
        Rect both = expected.Bounds.Union(actual.Bounds);
        int largest = 0,
            largestX = 0,
            largestY = 0,
            kept = 0;
        for (int y = (int)MathF.Floor(both.Y); y < (int)MathF.Ceiling(both.Bottom); y++)
        {
            for (int x = (int)MathF.Floor(both.X); x < (int)MathF.Ceiling(both.Right); x++)
            {
                if (within is { } area && !area.Contains(new Point(x + 0.5f, y + 0.5f)))
                    continue;

                for (int channel = 0; channel < 4; channel++)
                {
                    int difference = Math.Abs(ByteAt(actual, x, y, channel) - ByteAt(expected, x, y, channel));
                    if (difference > largest)
                        (largest, largestX, largestY) = (difference, x, y);
                }

                if (ByteAt(expected, x, y, 3) > 0)
                    kept++;
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.Positive, "the crop must keep something");
            Assert.That(
                largest,
                Is.LessThanOrEqualTo(2),
                $"the result differs by {largest} at ({largestX}, {largestY}); bounds {actual.Bounds}, expected {expected.Bounds}"
            );
        });
    }

    // A channel's byte at a position, and 0 outside the raster.
    private static int ByteAt((Rect Bounds, byte[][] Rows) image, int x, int y, int channel)
    {
        int column = x - (int)MathF.Round(image.Bounds.X),
            row = y - (int)MathF.Round(image.Bounds.Y);
        return row >= 0 && row < image.Rows.Length && column >= 0 && column < image.Rows[row].Length / 4
            ? image.Rows[row][(column * 4) + channel]
            : 0;
    }

    private static FilterEffectRenderNode CreateCropFilter(
        Rect crop,
        GradientSpreadMethod spreadMethod,
        Size blur = default,
        bool customFirst = false,
        bool lumaFirst = false
    ) => new(new CropEffect(crop, spreadMethod, blur, customFirst, lumaFirst).ToResource(CompositionContext.Default));

    private static EllipseRenderNode CreateSource() => new(s_sourceBounds, Brushes.Resource.White, null);

    private static RenderNodeRenderer CreateRenderer(RenderNode node, Rect? requestedRegion = null) =>
        new(
            node,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                OutputScale = 1,
                MaxWorkingScale = 4,
                RequestedRegion = requestedRegion,
                CacheOptions = RenderCacheOptions.Disabled,
                Purpose = RenderRequestPurpose.Frame,
            },
            new CpuRenderTargetFactory()
        );

    private static Bitmap RenderNestedSkiaReference(Rect outputBounds, GradientSpreadMethod spreadMethod)
    {
        PixelRect deviceBounds = PixelRect.FromRect(outputBounds, 1);
        using RenderTarget target = new CpuRenderTarget(deviceBounds.Size);
        using var canvas = new ImmediateCanvas(
            target,
            RenderIntent.Preview,
            density: 1,
            maxWorkingScale: 4,
            logicalSize: deviceBounds.ToRect(1).Size
        );
        canvas.Clear();

        using SKImageFilter crop = SKImageFilter.CreateCrop(s_crop.ToSKRect(), spreadMethod.ToSKShaderTileMode());
        using var paint = new SKPaint { ImageFilter = crop };
        Rect rasterBounds = deviceBounds.ToRect(1);
        using (canvas.PushTransform(Matrix.CreateTranslation(-rasterBounds.X, -rasterBounds.Y)))
        using (canvas.PushBlendMode(BlendMode.SrcOver))
        using (canvas.PushTransform(Matrix.Identity))
        using (canvas.PushPaint(paint, s_sourceBounds))
        {
            canvas.DrawEllipse(s_sourceBounds, Brushes.Resource.White, null);
        }

        return target.Snapshot();
    }

    // Draws its pieces, each a solid colour on whole pixels, as one value made at a density of 1.
    private sealed class PiecesNode(ImmutableArray<(Rect Rect, Color Color)> pieces) : RenderNode
    {
        public override void Process(RenderNodeContext context) =>
            context.Publish(
                context.OpaqueSource(
                    OpaqueRenderDescription.Create(
                        pieces,
                        static (session, pieces) =>
                        {
                            using OpaqueRenderOutput output = session.CreateOutput(
                                session.OutputPlacement.LogicalBounds
                            );
                            output.Canvas.Use(canvas =>
                            {
                                foreach ((Rect rect, Color color) in pieces)
                                {
                                    using (canvas.PushClip(rect))
                                        canvas.Clear(color);
                                }
                            });
                            session.Publish(output);
                        },
                        OpaqueRenderBoundsContract.Source(
                            pieces.Aggregate(Rect.Empty, static (bounds, piece) => bounds.Union(piece.Rect))
                        ),
                        RenderHitTestContract.OutputBounds,
                        RenderValueCardinality.Single,
                        RenderScaleContract.Custom(static _ => 1f)
                    )
                )
            );
    }

    [SuppressResourceClassGeneration]
    private sealed partial class CropEffect(
        Rect crop,
        GradientSpreadMethod spreadMethod,
        Size blur,
        bool customFirst,
        bool lumaFirst
    ) : FilterEffect
    {
        private void ApplyEffect(FilterEffectContext context)
        {
            if (customFirst)
                context.CustomEffect(0, static (_, _) => { }, static (_, bounds) => bounds);
            if (lumaFirst)
                context.LuminanceToAlpha();
            context.Crop(crop, spreadMethod);
            if (blur.Width > 0 || blur.Height > 0)
                context.Blur(blur);
        }

        public override Resource ToResource(CompositionContext context)
        {
            var resource = new Resource();
            bool versionBumped = false;
            resource.Reconcile(this, context, ref versionBumped);
            return resource;
        }

        public new sealed class Resource : FilterEffect.Resource
        {
            public Resource() { }

            protected override void ApplyTo(FilterEffectContext context) =>
                ((CropEffect)RequireOriginal()).ApplyEffect(context);
        }
    }
}
