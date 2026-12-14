using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine.Graphics;

// SvgDrawable: inline markup and file sources measure by the SVG's intrinsic size, scale as vectors
// through Width/Height + FitMode, tint through a color filter, and degrade to nothing on bad markup.
[TestFixture]
[NonParallelizable]
public class SvgDrawableTests
{
    // The left half is opaque red, and the edge is on a whole logical pixel.
    private const string HalfRed = """
        <svg xmlns="http://www.w3.org/2000/svg" width="20" height="10">
          <rect width="10" height="10" fill="#ff0000"/>
        </svg>
        """;

    private const string SolidBlue10 = """
        <svg xmlns="http://www.w3.org/2000/svg" width="10" height="10">
          <rect width="10" height="10" fill="#0000ff"/>
        </svg>
        """;

    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("beutl-svg-drawable-").FullName;
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public void InlineContent_MeasuresIntrinsicSizeFromWidthAndHeight()
    {
        SvgDrawable drawable = CreateInline(HalfRed);
        using var resource = (SvgDrawable.Resource)drawable.ToResource(CompositionContext.Default);

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(20, 10)));
    }

    [Test]
    public void InlineContent_WithOnlyAViewBox_MeasuresTheViewBoxSize()
    {
        SvgDrawable drawable = CreateInline("""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="5 5 30 40">
              <rect x="5" y="5" width="30" height="40" fill="#ff0000"/>
            </svg>
            """);
        using var resource = (SvgDrawable.Resource)drawable.ToResource(CompositionContext.Default);

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(30, 40)));
    }

    [Test]
    public void InlineContent_RendersItsPixels()
    {
        SvgDrawable drawable = CreateInline(HalfRed);
        using Bitmap bitmap = Render(drawable, 20, 10);

        Assert.Multiple(() =>
        {
            AssertRed(bitmap, 5, 5);
            AssertTransparent(bitmap, 15, 5);
        });
    }

    [Test]
    public void FileSource_MeasuresAndRenders()
    {
        SvgDrawable drawable = CreateFile(WriteSvg(HalfRed));
        using (var resource = (SvgDrawable.Resource)drawable.ToResource(CompositionContext.Default))
        {
            Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(20, 10)));
        }

        using Bitmap bitmap = Render(drawable, 20, 10);
        AssertRed(bitmap, 5, 5);
    }

    [Test]
    public void InlineContent_TakesPrecedenceOverSource()
    {
        SvgDrawable drawable = CreateFile(WriteSvg(SolidBlue10));
        drawable.SvgContent.Value = HalfRed;
        using var resource = (SvgDrawable.Resource)drawable.ToResource(CompositionContext.Default);

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(20, 10)));
    }

    [Test]
    public void ExplicitWidthAndHeight_ContainPreservesAspectAndCentres()
    {
        SvgDrawable drawable = CreateInline(HalfRed);
        drawable.Width.Value = 100;
        drawable.Height.Value = 100;
        using var resource = (SvgDrawable.Resource)drawable.ToResource(CompositionContext.Default);
        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(100, 100)));

        using Bitmap bitmap = Render(drawable, 100, 100);

        // Contain scales 20x10 by 5 into 100x50, centred vertically: y 25..75, red on the left half.
        Assert.Multiple(() =>
        {
            AssertRed(bitmap, 10, 30);
            AssertTransparent(bitmap, 90, 30);
            AssertTransparent(bitmap, 50, 10);
            AssertTransparent(bitmap, 50, 90);
        });
    }

    [Test]
    public void ExplicitWidthAndHeight_CoverCropsOverflow()
    {
        SvgDrawable drawable = CreateInline(HalfRed);
        drawable.Width.Value = 10;
        drawable.Height.Value = 10;
        drawable.FitMode.Value = MediaFitMode.Cover;
        using Bitmap bitmap = Render(drawable, 10, 10);

        // Cover scales by 1 into 20x10 and centre-crops x 5..15: red on the left, empty on the right.
        Assert.Multiple(() =>
        {
            AssertRed(bitmap, 2, 5);
            AssertTransparent(bitmap, 8, 5);
        });
    }

    [TestCase(40f, 0f, 40f, 20f)]
    [TestCase(0f, 5f, 10f, 5f)]
    public void SingleDimension_ScalesUniformlyPreservingAspect(
        float width, float height, float expectedWidth, float expectedHeight)
    {
        SvgDrawable drawable = CreateInline(HalfRed);
        drawable.Width.Value = width;
        drawable.Height.Value = height;
        using var resource = (SvgDrawable.Resource)drawable.ToResource(CompositionContext.Default);

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(expectedWidth, expectedHeight)));
    }

    [Test]
    public void SingleDimension_RendersAtTheScaledSize()
    {
        SvgDrawable drawable = CreateInline(HalfRed);
        drawable.Width.Value = 40;
        using Bitmap bitmap = Render(drawable, 40, 20);

        Assert.Multiple(() =>
        {
            AssertRed(bitmap, 5, 5);
            AssertTransparent(bitmap, 35, 5);
        });
    }

    [Test]
    public void FitModeNone_IgnoresWidthAndHeight()
    {
        SvgDrawable drawable = CreateInline(HalfRed);
        drawable.Width.Value = 100;
        drawable.Height.Value = 100;
        drawable.FitMode.Value = MediaFitMode.None;
        using var resource = (SvgDrawable.Resource)drawable.ToResource(CompositionContext.Default);

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(20, 10)));
    }

    [Test]
    public void Tint_RecolorsTheDrawingKeepingItsAlphaShape()
    {
        SvgDrawable drawable = CreateInline(HalfRed);
        drawable.Tint.Value = Color.FromRgb(0, 0, 255);
        using Bitmap bitmap = Render(drawable, 20, 10);

        Rgba tinted = ImageMetrics.ReadPixel(bitmap, 5, 5);
        Assert.Multiple(() =>
        {
            Assert.That(tinted.Blue, Is.GreaterThan(tinted.Red), "the red half should be tinted blue");
            Assert.That(tinted.Blue, Is.GreaterThan(tinted.Green));
            Assert.That(tinted.Alpha, Is.GreaterThan(0.9f));
            AssertTransparent(bitmap, 15, 5);
        });
    }

    [TestCase("not an svg")]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"100000\" height=\"10\"/>")]
    public void InvalidOrEmptyMarkup_MeasuresEmptyAndRendersNothing(string content)
    {
        SvgDrawable drawable = CreateInline(content);
        using (var resource = (SvgDrawable.Resource)drawable.ToResource(CompositionContext.Default))
        {
            Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(Size.Empty));
        }

        using Bitmap bitmap = Render(drawable, 20, 10);
        AssertTransparent(bitmap, 5, 5);
    }

    [Test]
    public void NoSourceAndNoContent_MeasuresEmpty()
    {
        var drawable = new SvgDrawable();
        using var resource = (SvgDrawable.Resource)drawable.ToResource(CompositionContext.Default);

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(Size.Empty));
    }

    [Test]
    public void Reconcile_PicksUpContentChanges()
    {
        SvgDrawable drawable = CreateInline(HalfRed);
        using var resource = (SvgDrawable.Resource)drawable.ToResource(CompositionContext.Default);
        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(20, 10)));

        drawable.SvgContent.Value = SolidBlue10;
        bool versionBumped = false;
        resource.Reconcile(drawable, new CompositionContext(MediaTime.Zero), ref versionBumped);

        Assert.Multiple(() =>
        {
            Assert.That(versionBumped, Is.True);
            Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(10, 10)));
        });
    }

    [Test]
    public void Defaults_AreAutoSizeContainAndNoTint()
    {
        var drawable = new SvgDrawable();

        Assert.Multiple(() =>
        {
            Assert.That(drawable.Source.Value, Is.Null);
            Assert.That(drawable.SvgContent.Value, Is.EqualTo(string.Empty));
            Assert.That(drawable.Width.Value, Is.EqualTo(0f));
            Assert.That(drawable.Height.Value, Is.EqualTo(0f));
            Assert.That(drawable.FitMode.Value, Is.EqualTo(MediaFitMode.Contain));
            Assert.That(drawable.FocalPoint.Value, Is.EqualTo(RelativePoint.Center));
            Assert.That(drawable.Tint.Value, Is.Null);
            Assert.That(drawable.Width.IsAnimatable, Is.True);
            Assert.That(drawable.Height.IsAnimatable, Is.True);
            Assert.That(drawable.FitMode.IsAnimatable, Is.True);
        });
    }

    [Test]
    public void Serialization_RoundTrips()
    {
        var drawable = CreateInline(HalfRed);
        drawable.Width.Value = 320;
        drawable.Height.Value = 180;
        drawable.FitMode.Value = MediaFitMode.Cover;
        drawable.FocalPoint.Value = RelativePoint.TopLeft;
        drawable.Tint.Value = Color.FromRgb(0x33, 0x66, 0x99);

        JsonObject json = CoreSerializer.SerializeToJsonObject(drawable);
        var restored = (SvgDrawable)CoreSerializer.DeserializeFromJsonObject(json, typeof(SvgDrawable));

        Assert.Multiple(() =>
        {
            Assert.That(json.ContainsKey(nameof(SvgDrawable.SvgContent)), Is.True);
            Assert.That(json.ContainsKey(nameof(SvgDrawable.Tint)), Is.True);
            Assert.That(restored.SvgContent.Value, Is.EqualTo(HalfRed));
            Assert.That(restored.Width.Value, Is.EqualTo(320f));
            Assert.That(restored.Height.Value, Is.EqualTo(180f));
            Assert.That(restored.FitMode.Value, Is.EqualTo(MediaFitMode.Cover));
            Assert.That(restored.FocalPoint.Value, Is.EqualTo(RelativePoint.TopLeft));
            Assert.That(restored.Tint.Value, Is.EqualTo(Color.FromRgb(0x33, 0x66, 0x99)));
            Assert.That(restored.Width.IsAnimatable, Is.True);
        });
    }

    [Test]
    public void Serialization_RoundTripsFileSource()
    {
        SvgDrawable drawable = CreateFile(WriteSvg(HalfRed));

        JsonObject json = CoreSerializer.SerializeToJsonObject(drawable);
        var restored = (SvgDrawable)CoreSerializer.DeserializeFromJsonObject(json, typeof(SvgDrawable));

        Assert.That(restored.Source.Value, Is.Not.Null);
        Assert.That(restored.Source.Value!.Uri.LocalPath, Is.EqualTo(drawable.Source.Value!.Uri.LocalPath));
    }

    [Test]
    public void An_SVG_stays_sharp_when_it_is_scaled_up()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            SvgDrawable drawable = CreateInline(HalfRed);
            using Drawable.Resource resource = drawable.ToResource(CompositionContext.Default);

            using Bitmap rendered = GoldenImageHarness.RenderAtScale(resource, new PixelSize(20, 10), 8f);

            // The edge is at device x = 80. Rasterizing the SVG at declared 20x10 would blur across pixels 76..83.
            Assert.Multiple(() =>
            {
                Assert.That(ReadRed(rendered, 78, 40), Is.EqualTo(1f).Within(0.001f));
                Assert.That(ReadRed(rendered, 79, 40), Is.EqualTo(1f).Within(0.001f));
                Assert.That(ReadRed(rendered, 80, 40), Is.EqualTo(0f).Within(0.001f));
                Assert.That(ReadRed(rendered, 81, 40), Is.EqualTo(0f).Within(0.001f));
            });
        });
    }

    private static SvgDrawable CreateInline(string content)
        => new()
        {
            AlignmentX = { Value = AlignmentX.Left },
            AlignmentY = { Value = AlignmentY.Top },
            SvgContent = { Value = content },
        };

    private static SvgDrawable CreateFile(string path)
    {
        var source = new ImageSource();
        source.ReadFrom(new Uri(path));
        return new SvgDrawable
        {
            AlignmentX = { Value = AlignmentX.Left },
            AlignmentY = { Value = AlignmentY.Top },
            Source = { Value = source },
        };
    }

    private string WriteSvg(string content)
    {
        string path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".svg");
        File.WriteAllText(path, content);
        return path;
    }

    private static Bitmap Render(Drawable drawable, int width, int height)
        => RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(width, height);
            renderer.Render(RendererTestSupport.CreateFrame(new PixelSize(width, height), drawable));
            return renderer.Snapshot();
        });

    private static void AssertRed(Bitmap bitmap, int x, int y)
    {
        Rgba pixel = ImageMetrics.ReadPixel(bitmap, x, y);
        Assert.That(pixel.Red, Is.GreaterThan(pixel.Blue), $"pixel ({x}, {y}) should be red");
        Assert.That(pixel.Alpha, Is.GreaterThan(0.9f), $"pixel ({x}, {y}) should be opaque");
    }

    private static void AssertTransparent(Bitmap bitmap, int x, int y)
        => Assert.That(ImageMetrics.AlphaAt(bitmap, x, y), Is.LessThan(0.05f), $"pixel ({x}, {y}) should be transparent");

    private static float ReadRed(Bitmap bitmap, int x, int y)
    {
        ReadOnlySpan<ushort> row = bitmap.GetRow<ushort>(y);
        return (float)BitConverter.UInt16BitsToHalf(row[x * 4]);
    }
}
