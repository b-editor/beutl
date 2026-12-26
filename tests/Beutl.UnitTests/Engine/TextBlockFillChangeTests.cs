using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine;

// A fill changed in place, such as an animated color, repaints the text without laying it out again. A fill
// replaced by another brush still lays it out again, since the runs hold the fill they were laid out with.
[TestFixture]
public class TextBlockFillChangeTests
{
    private const int Width = 400;
    private const int Height = 300;

    // The red run has a color of its own, which it keeps while the fill changes.
    private const string Text = "吾輩は<#ff0000>猫</#>である\nAg 縦と横";

    [OneTimeSetUp]
    public void RegisterFonts()
    {
        _ = TypefaceProvider.Typeface();
    }

    [TestCase(WritingMode.HorizontalTb, false)]
    [TestCase(WritingMode.VerticalRl, false)]
    [TestCase(WritingMode.HorizontalTb, true)]
    [TestCase(WritingMode.VerticalRl, true)]
    public void AFillChangedInPlaceKeepsTheLayout(WritingMode writingMode, bool split)
    {
        var fill = new SolidColorBrush(Colors.White);
        TextBlock block = CreateTextBlock(fill, writingMode, split);
        CompositionContext context = CreateContext();
        using var resource = (TextBlock.Resource)block.ToResource(context);
        TextElements elements = resource.GetTextElements();
        VerticalTextLayout? vertical = writingMode == WritingMode.VerticalRl ? resource.GetVerticalLayout() : null;
        TextPartLayout? parts = split ? resource.GetTextPartLayout() : null;
        int version = resource.Version;

        fill.Color.Value = Colors.Orange;
        Reconcile(resource, block, context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.Version, Is.GreaterThan(version), "A changed fill still has to be drawn again.");
            Assert.That(resource.GetTextElements(), Is.SameAs(elements));
            if (vertical is not null)
                Assert.That(resource.GetVerticalLayout(), Is.SameAs(vertical));
            if (parts is not null)
                Assert.That(resource.GetTextPartLayout(), Is.SameAs(parts));
        }
    }

    [Test]
    public void AFillReplacedByAnotherLaysTheTextOutAgain()
    {
        TextBlock block = CreateTextBlock(new SolidColorBrush(Colors.White), WritingMode.HorizontalTb, false);
        CompositionContext context = CreateContext();
        using var resource = (TextBlock.Resource)block.ToResource(context);
        TextElements elements = resource.GetTextElements();

        block.Fill.Value = new SolidColorBrush(Colors.Orange);
        Reconcile(resource, block, context);

        TextElements laidOutAgain = resource.GetTextElements();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(laidOutAgain, Is.Not.SameAs(elements));
            Assert.That(
                laidOutAgain.Where(element => element.Text != "猫").Select(element => element.Brush),
                Is.All.SameAs(resource.Fill),
                "The runs without a color of their own paint with the new fill."
            );
        }
    }

    // Draws a second frame on the renderer of the first and compares it with a fresh layout of the end state. The
    // editor's node cache is off by default, so a missed redraw shows in Version rather than here; this catches a
    // layout that keeps painting with what the fill was.
    [TestCase(WritingMode.HorizontalTb, false, false)]
    [TestCase(WritingMode.HorizontalTb, false, true)]
    [TestCase(WritingMode.VerticalRl, false, true)]
    [TestCase(WritingMode.HorizontalTb, true, true)]
    [TestCase(WritingMode.VerticalRl, true, false)]
    public void ChangingTheFillPaintsWhatAFreshLayoutPaints(WritingMode writingMode, bool split, bool gradient)
    {
        Brush fill = gradient ? CreateGradient(Colors.White, Colors.Gold) : new SolidColorBrush(Colors.White);
        var pen = new Pen();
        pen.Thickness.Value = 3;
        pen.Brush.Value = new SolidColorBrush(Colors.Navy);
        pen.StrokeAlignment.Value = StrokeAlignment.Outside;
        TextBlock block = CreateTextBlock(fill, writingMode, split, pen);
        CompositionContext context = CreateContext();
        using var resource = (TextBlock.Resource)block.ToResource(context);

        (Bitmap first, Bitmap second) = RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(Width, Height);
            Bitmap before = Render(renderer, resource);
            if (fill is LinearGradientBrush linear)
                linear.GradientStops[1].Color.Value = Colors.Teal;
            else
                ((SolidColorBrush)fill).Color.Value = Colors.Orange;
            Reconcile(resource, block, context);
            return (before, Render(renderer, resource));
        });
        using (first)
        using (second)
        using (var fresh = (TextBlock.Resource)block.ToResource(CreateContext()))
        {
            using Bitmap expected = RenderThread.Dispatcher.Invoke(() =>
            {
                using Renderer renderer = RendererTestSupport.CreateCpuRenderer(Width, Height);
                return Render(renderer, fresh);
            });

            Assert.That(
                second.GetPixelSpan<ushort>().SequenceEqual(first.GetPixelSpan<ushort>()),
                Is.False,
                "The fill did not change what was drawn."
            );
            GoldenImageHarness.AssertByteIdentical(expected, second, "second frame", requireVisibleContent: true);
        }
    }

    private static CompositionContext CreateContext() => new(MediaTime.Zero) { Fonts = TestFonts.Manager };

    private static void Reconcile(TextBlock.Resource resource, TextBlock block, CompositionContext context)
    {
        bool versionBumped = false;
        resource.Reconcile(block, context, ref versionBumped);
    }

    private static Bitmap Render(Renderer renderer, TextBlock.Resource resource)
    {
        renderer.Render(
            new CompositionFrame(
                [resource],
                new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
                new PixelSize(Width, Height),
                null
            )
        );
        return renderer.Snapshot();
    }

    private static LinearGradientBrush CreateGradient(Color start, Color end)
    {
        var gradient = new LinearGradientBrush();
        gradient.GradientStops.Add(new GradientStop(start, 0));
        gradient.GradientStops.Add(new GradientStop(end, 1));
        return gradient;
    }

    private static TextBlock CreateTextBlock(Brush fill, WritingMode writingMode, bool split, Pen? pen = null)
    {
        Typeface typeface = TypefaceProvider.Typeface();
        var block = new TextBlock();
        block.FontFamily.Value = typeface.FontFamily;
        block.Size.Value = 40;
        block.Text.Value = Text;
        block.Fill.Value = fill;
        block.Pen.Value = pen;
        block.WritingMode.Value = writingMode;
        block.SplitByCharacters.Value = split;
        return block;
    }
}
