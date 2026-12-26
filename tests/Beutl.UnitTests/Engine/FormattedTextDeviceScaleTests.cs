using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.UnitTests.Engine;

[TestFixture]
public class FormattedTextDeviceScaleTests
{
    [Test]
    public void GetTextBlob_WithDeviceDensity_ShapesAtScaledFontSize()
    {
        using FormattedText text = TypefaceProvider.CreateText("Scale", 24f, spacing: 1f);
        Rect logicalLayoutBounds = text.Bounds;

        SKRect logicalBounds = text.GetTextBlob()!.Bounds;
        SKRect deviceBounds = text.GetTextBlob(2f)!.Bounds;

        Assert.That(deviceBounds.Width, Is.GreaterThan(logicalBounds.Width * 1.5f));
        Assert.That(deviceBounds.Height, Is.GreaterThan(logicalBounds.Height * 1.5f));
        Assert.That(text.Bounds, Is.EqualTo(logicalLayoutBounds));
    }

    [Test]
    public void GetStrokePath_WithDeviceDensity_ReturnsDenseScaledPathWithoutMutatingLogicalBounds()
    {
        using FormattedText text = TypefaceProvider.CreateText("Scale", 24f, spacing: 1f);
        text.Pen = new Pen { Thickness = { Value = 2f }, Brush = { Value = Brushes.White } }.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager }
        );
        Rect logicalActualBounds = text.ActualBounds;

        SKPath logicalStroke = text.GetStrokePath()!;
        SKPath deviceStroke = text.GetStrokePath(2f)!;

        Assert.That(deviceStroke.Bounds.Width, Is.GreaterThan(logicalStroke.Bounds.Width * 1.5f));
        Assert.That(deviceStroke.Bounds.Height, Is.GreaterThan(logicalStroke.Bounds.Height * 1.5f));
        Assert.That(text.ActualBounds, Is.EqualTo(logicalActualBounds));
    }

    [Test]
    public void GetTextBlob_EmptyText_ReturnsNullInsteadOfThrowing()
    {
        using FormattedText text = TypefaceProvider.CreateText("Scale", 24f, spacing: 1f);
        text.Text = string.Empty;

        Assert.That(text.GetTextBlob(), Is.Null);
        Assert.That(text.GetTextBlob(2f), Is.Null);
    }

    [Test]
    public void GetTextBlob_AfterPropertyChange_ReshapesScaledBlob()
    {
        using FormattedText text = TypefaceProvider.CreateText("Scale", 24f, spacing: 1f);
        SKTextBlob before = text.GetTextBlob(2f)!;
        float beforeWidth = before.Bounds.Width;

        // Re-measuring on a property change must clear the scaled cache; otherwise the wrapper would
        // serve the stale blob shaped at the old size instead of reshaping at the new one.
        text.Size = 48f;
        SKTextBlob after = text.GetTextBlob(2f)!;

        Assert.That(
            ReferenceEquals(before, after),
            Is.False,
            "a property change must invalidate the scaled cache so a re-access reshapes"
        );
        Assert.That(
            after.Bounds.Width,
            Is.GreaterThan(beforeWidth),
            "the larger font size must produce a wider device blob"
        );
    }
}
