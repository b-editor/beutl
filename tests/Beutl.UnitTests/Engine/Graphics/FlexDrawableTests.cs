using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine.Graphics;

[TestFixture]
public sealed class FlexDrawableTests
{
    private static RectShape CreateRect(float width, float height, Brush? fill = null)
    {
        var shape = new RectShape();
        shape.Width.Value = width;
        shape.Height.Value = height;
        if (fill != null)
            shape.Fill.Value = fill;
        return shape;
    }

    private static FlexDrawable CreateFlex(Action<FlexDrawable>? configure, params Drawable[] children)
    {
        var flex = new FlexDrawable();
        foreach (Drawable child in children)
            flex.Children.Add(child);
        configure?.Invoke(flex);
        return flex;
    }

    private static (Size ContainerSize, IReadOnlyList<FlexDrawable.FlexPlacement> Placements)
        Arrange(FlexDrawable flex, out FlexDrawable.Resource resource)
    {
        resource = flex.ToResource(CompositionContext.Default);
        return resource.Arrange(Size.Infinity);
    }

    private static void AssertPosition(FlexDrawable.FlexPlacement placement, float x, float y)
    {
        Assert.That(placement.Position.X, Is.EqualTo(x).Within(0.001f), "X");
        Assert.That(placement.Position.Y, Is.EqualTo(y).Within(0.001f), "Y");
    }

    [Test]
    public void Column_AutoSize_StacksWithGapAndPadding()
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Gap.Value = 10;
                f.Padding.Value = new Thickness(5, 7, 11, 13);
            },
            CreateRect(100, 20),
            CreateRect(50, 30));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(116, 80)));
            Assert.That(placements, Has.Count.EqualTo(2));
            AssertPosition(placements[0], 5, 7);
            AssertPosition(placements[1], 5, 37);
            Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(size));
        }
    }

    [Test]
    public void Row_AutoSize_StacksWithGap()
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.Row;
                f.Gap.Value = 5;
            },
            CreateRect(30, 10),
            CreateRect(40, 25));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(75, 25)));
            AssertPosition(placements[0], 0, 0);
            AssertPosition(placements[1], 35, 0);
        }
    }

    [Test]
    public void RowGapAndColumnGap_OverrideGapPerAxis()
    {
        // Row direction: the main-axis gap between columns is ColumnGap, the cross gap is RowGap.
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.Row;
                f.Gap.Value = 100;
                f.ColumnGap.Value = 4;
                f.RowGap.Value = 6;
                f.Wrap.Value = FlexWrap.Wrap;
                f.Width.Value = 100;
            },
            CreateRect(40, 10),
            CreateRect(40, 10),
            CreateRect(40, 10));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            // Line 1 holds two children (40 + 4 + 40 = 84); the third wraps below RowGap 6.
            Assert.That(size, Is.EqualTo(new Size(100, 26)));
            AssertPosition(placements[0], 0, 0);
            AssertPosition(placements[1], 44, 0);
            AssertPosition(placements[2], 0, 16);
        }
    }

    [TestCase(FlexJustifyContent.Start, new float[] { 0, 50, 100 })]
    [TestCase(FlexJustifyContent.Center, new float[] { 75, 125, 175 })]
    [TestCase(FlexJustifyContent.End, new float[] { 150, 200, 250 })]
    [TestCase(FlexJustifyContent.SpaceBetween, new float[] { 0, 125, 250 })]
    [TestCase(FlexJustifyContent.SpaceAround, new float[] { 25, 125, 225 })]
    [TestCase(FlexJustifyContent.SpaceEvenly, new float[] { 37.5f, 125, 212.5f })]
    public void JustifyContent_DistributesSpareMainAxisSpace(FlexJustifyContent justify, float[] expectedX)
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.Row;
                f.Width.Value = 300;
                f.JustifyContent.Value = justify;
            },
            CreateRect(50, 10),
            CreateRect(50, 10),
            CreateRect(50, 10));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(300, 10)));
            for (int i = 0; i < expectedX.Length; i++)
                AssertPosition(placements[i], expectedX[i], 0);
        }
    }

    [Test]
    public void JustifyContent_AppliesOnColumnMainAxis()
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Height.Value = 200;
                f.JustifyContent.Value = FlexJustifyContent.End;
            },
            CreateRect(10, 50),
            CreateRect(10, 50));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(10, 200)));
            AssertPosition(placements[0], 0, 100);
            AssertPosition(placements[1], 0, 150);
        }
    }

    [TestCase(FlexAlignItems.Start, new float[] { 0, 0 })]
    [TestCase(FlexAlignItems.Center, new float[] { 40, 30 })]
    [TestCase(FlexAlignItems.End, new float[] { 80, 60 })]
    [TestCase(FlexAlignItems.Stretch, new float[] { 0, 0 })]
    public void AlignItems_AlignsWithinExplicitCrossAxis(FlexAlignItems align, float[] expectedY)
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.Row;
                f.Height.Value = 100;
                f.AlignItems.Value = align;
            },
            CreateRect(50, 20),
            CreateRect(50, 40));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(100, 100)));
            AssertPosition(placements[0], 0, expectedY[0]);
            AssertPosition(placements[1], 50, expectedY[1]);
        }
    }

    [Test]
    public void AlignItems_AlignsWithinTallestChildWhenAutoSized()
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.Row;
                f.AlignItems.Value = FlexAlignItems.Center;
            },
            CreateRect(50, 20),
            CreateRect(50, 40));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(100, 40)));
            AssertPosition(placements[0], 0, 10);
            AssertPosition(placements[1], 50, 0);
        }
    }

    [Test]
    public void Wrap_RowBreaksIntoMultipleLines()
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.Row;
                f.Wrap.Value = FlexWrap.Wrap;
                f.Width.Value = 100;
                f.Gap.Value = 10;
            },
            CreateRect(40, 10),
            CreateRect(40, 10),
            CreateRect(40, 10));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(100, 30)));
            AssertPosition(placements[0], 0, 0);
            AssertPosition(placements[1], 50, 0);
            AssertPosition(placements[2], 0, 20);
        }
    }

    [Test]
    public void Wrap_ColumnBreaksIntoMultipleColumns()
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Wrap.Value = FlexWrap.Wrap;
                f.Height.Value = 100;
                f.Gap.Value = 10;
            },
            CreateRect(10, 40),
            CreateRect(10, 40),
            CreateRect(10, 40));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(30, 100)));
            AssertPosition(placements[0], 0, 0);
            AssertPosition(placements[1], 0, 50);
            AssertPosition(placements[2], 20, 0);
        }
    }

    [Test]
    public void NoWrap_KeepsSingleLineWhenChildrenOverflow()
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.Row;
                f.Width.Value = 100;
            },
            CreateRect(60, 10),
            CreateRect(60, 10));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(100, 10)));
            AssertPosition(placements[0], 0, 0);
            AssertPosition(placements[1], 60, 0);
        }
    }

    [Test]
    public void ReverseDirections_MirrorChildOrder()
    {
        FlexDrawable rowReverse = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.RowReverse;
                f.Width.Value = 300;
            },
            CreateRect(50, 10),
            CreateRect(50, 10));

        (Size rowSize, IReadOnlyList<FlexDrawable.FlexPlacement> rowPlacements) =
            Arrange(rowReverse, out var rowResource);
        using (rowResource)
        {
            Assert.That(rowSize, Is.EqualTo(new Size(300, 10)));
            AssertPosition(rowPlacements[0], 250, 0);
            AssertPosition(rowPlacements[1], 200, 0);
        }

        FlexDrawable columnReverse = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.ColumnReverse;
                f.Height.Value = 200;
            },
            CreateRect(10, 50),
            CreateRect(10, 50));

        (Size columnSize, IReadOnlyList<FlexDrawable.FlexPlacement> columnPlacements) =
            Arrange(columnReverse, out var columnResource);
        using (columnResource)
        {
            Assert.That(columnSize, Is.EqualTo(new Size(10, 200)));
            AssertPosition(columnPlacements[0], 0, 150);
            AssertPosition(columnPlacements[1], 0, 100);
        }
    }

    [Test]
    public void DisabledChild_OccupiesNoSlot()
    {
        RectShape disabled = CreateRect(10, 10);
        disabled.IsEnabled.Value = false;
        FlexDrawable flex = CreateFlex(
            f => f.Gap.Value = 5,
            CreateRect(10, 10),
            disabled,
            CreateRect(10, 10));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(10, 25)));
            Assert.That(placements, Has.Count.EqualTo(2));
            AssertPosition(placements[0], 0, 0);
            AssertPosition(placements[1], 0, 15);
        }
    }

    [Test]
    public void EmptyContainer_MeasuresPaddingOrExplicitSize()
    {
        FlexDrawable padded = CreateFlex(f => f.Padding.Value = new Thickness(5));
        (Size paddedSize, IReadOnlyList<FlexDrawable.FlexPlacement> paddedPlacements) =
            Arrange(padded, out var paddedResource);
        using (paddedResource)
        {
            Assert.That(paddedSize, Is.EqualTo(new Size(10, 10)));
            Assert.That(paddedPlacements, Is.Empty);
        }

        FlexDrawable explicitFlex = CreateFlex(
            f =>
            {
                f.Width.Value = 70;
                f.Height.Value = 80;
            });
        (Size explicitSize, _) = Arrange(explicitFlex, out var explicitResource);
        using (explicitResource)
            Assert.That(explicitSize, Is.EqualTo(new Size(70, 80)));
    }

    [Test]
    public void NestedFlex_MeasuresAsSingleChild()
    {
        FlexDrawable inner = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.Row;
                f.Gap.Value = 5;
            },
            CreateRect(10, 10),
            CreateRect(20, 10));
        FlexDrawable flex = CreateFlex(null, inner, CreateRect(30, 10));

        (Size size, IReadOnlyList<FlexDrawable.FlexPlacement> placements) = Arrange(flex, out var resource);
        using (resource)
        {
            Assert.That(size, Is.EqualTo(new Size(35, 20)));
            AssertPosition(placements[0], 0, 0);
            Assert.That(placements[0].Size, Is.EqualTo(new Size(35, 10)));
            AssertPosition(placements[1], 0, 10);
        }
    }

    [Test]
    public void Serialization_RoundTripsLayoutPropertiesAndChildren()
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.Row;
                f.JustifyContent.Value = FlexJustifyContent.SpaceBetween;
                f.AlignItems.Value = FlexAlignItems.Center;
                f.Wrap.Value = FlexWrap.Wrap;
                f.Gap.Value = 8;
                f.RowGap.Value = 3;
                f.ColumnGap.Value = 4;
                f.Padding.Value = new Thickness(1, 2, 3, 4);
                f.Width.Value = 200;
                f.Height.Value = 90;
                f.CornerRadius.Value = new CornerRadius(6);
                f.Background.Value = new SolidColorBrush(Colors.DarkSlateBlue);
            },
            CreateRect(40, 10),
            CreateRect(30, 20));

        var json = CoreSerializer.SerializeToJsonObject(flex);
        var restored = (FlexDrawable)CoreSerializer.DeserializeFromJsonObject(json, typeof(FlexDrawable));

        Assert.Multiple(() =>
        {
            Assert.That(restored.Direction.Value, Is.EqualTo(FlexDirection.Row));
            Assert.That(restored.JustifyContent.Value, Is.EqualTo(FlexJustifyContent.SpaceBetween));
            Assert.That(restored.AlignItems.Value, Is.EqualTo(FlexAlignItems.Center));
            Assert.That(restored.Wrap.Value, Is.EqualTo(FlexWrap.Wrap));
            Assert.That(restored.Gap.Value, Is.EqualTo(8f));
            Assert.That(restored.RowGap.Value, Is.EqualTo(3f));
            Assert.That(restored.ColumnGap.Value, Is.EqualTo(4f));
            Assert.That(restored.Padding.Value, Is.EqualTo(new Thickness(1, 2, 3, 4)));
            Assert.That(restored.Width.Value, Is.EqualTo(200f));
            Assert.That(restored.Height.Value, Is.EqualTo(90f));
            Assert.That(restored.CornerRadius.Value, Is.EqualTo(new CornerRadius(6)));
            Assert.That(restored.Background.Value, Is.Not.Null);
            Assert.That(restored.Children, Has.Count.EqualTo(2));
            var first = (RectShape)restored.Children[0];
            var second = (RectShape)restored.Children[1];
            Assert.That(first.Width.Value, Is.EqualTo(40f));
            Assert.That(first.Height.Value, Is.EqualTo(10f));
            Assert.That(second.Width.Value, Is.EqualTo(30f));
            Assert.That(second.Height.Value, Is.EqualTo(20f));
        });
    }

    [Test]
    [NonParallelizable]
    public void RenderedChildren_LandInTheirSlots()
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Direction.Value = FlexDirection.Row;
                f.Gap.Value = 10;
                f.AlignmentX.Value = AlignmentX.Left;
                f.AlignmentY.Value = AlignmentY.Top;
            },
            CreateRect(40, 40, Brushes.Red),
            CreateRect(40, 40, Brushes.Blue));

        using FlexDrawable.Resource resource = flex.ToResource(CompositionContext.Default);
        using Bitmap bitmap = RenderCpu(new PixelSize(200, 100), resource);

        Rgba red = ImageMetrics.ReadPixel(bitmap, 20, 20);
        Rgba gap = ImageMetrics.ReadPixel(bitmap, 45, 20);
        Rgba blue = ImageMetrics.ReadPixel(bitmap, 70, 20);
        Rgba outside = ImageMetrics.ReadPixel(bitmap, 150, 60);
        Assert.Multiple(() =>
        {
            Assert.That(red.Red, Is.GreaterThan(0.9f), "first child occupies x 0..40");
            Assert.That(red.Alpha, Is.GreaterThan(0.9f));
            Assert.That(gap.Alpha, Is.LessThan(0.01f), "the 10px gap stays empty");
            Assert.That(blue.Blue, Is.GreaterThan(0.9f), "second child occupies x 50..90");
            Assert.That(blue.Alpha, Is.GreaterThan(0.9f));
            Assert.That(outside.Alpha, Is.LessThan(0.01f));
        });
    }

    [Test]
    [NonParallelizable]
    public void RenderedBackground_DrawsRoundedCardBehindChildren()
    {
        FlexDrawable flex = CreateFlex(
            f =>
            {
                f.Padding.Value = new Thickness(10);
                f.Background.Value = Brushes.Blue;
                f.CornerRadius.Value = new CornerRadius(10);
                f.AlignmentX.Value = AlignmentX.Left;
                f.AlignmentY.Value = AlignmentY.Top;
            },
            CreateRect(40, 40, Brushes.Red));

        using FlexDrawable.Resource resource = flex.ToResource(CompositionContext.Default);
        using Bitmap bitmap = RenderCpu(new PixelSize(100, 100), resource);

        Rgba child = ImageMetrics.ReadPixel(bitmap, 30, 30);
        Rgba padding = ImageMetrics.ReadPixel(bitmap, 55, 30);
        Rgba cornerOutside = ImageMetrics.ReadPixel(bitmap, 2, 2);
        Assert.Multiple(() =>
        {
            Assert.That(child.Red, Is.GreaterThan(0.9f), "child sits inside the 10px padding");
            Assert.That(padding.Blue, Is.GreaterThan(0.9f), "background fills the padding area");
            Assert.That(cornerOutside.Alpha, Is.LessThan(0.01f), "corner radius cuts the card corner");
        });
    }

    private static Bitmap RenderCpu(PixelSize frame, Drawable.Resource resource)
    {
        using RenderTarget target = new CpuRenderTarget(frame.Width, frame.Height);
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview, 1, logicalSize: frame.ToSize(1));
        canvas.Clear();

        using var root = new DrawableRenderNode(resource);
        using (var context = new GraphicsContext2D(root, frame.ToSize(1), 1))
        {
            context.DrawDrawable(resource);
        }

        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Delivery,
            TargetDomain = new Rect(default, frame.ToSize(1)),
            OutputScale = 1,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            FusionMode = FusionMode.Enabled,
        });
        renderer.Render(canvas);
        return target.Snapshot();
    }
}
