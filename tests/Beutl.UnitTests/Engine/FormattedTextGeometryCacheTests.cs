using System.Reflection;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.UnitTests.Engine;

[TestFixture]
public class FormattedTextGeometryCacheTests
{
    private static readonly FieldInfo s_pathList = typeof(FormattedText).GetField(
        "_pathList",
        BindingFlags.NonPublic | BindingFlags.Instance
    )!;

    // Text drawn as one blob never asks for its glyphs one by one, so measuring it makes none of their geometries.
    [Test]
    public void Measuring_LeavesTheGlyphGeometriesUntilTheyAreAskedFor()
    {
        using FormattedText text = TypefaceProvider.CreateText("吾輩は猫", 64f);
        _ = text.Bounds;
        int beforeAsked = GeometriesMade(text);

        int count = text.ToGeometries().Length;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforeAsked, Is.Zero);
            Assert.That(count, Is.EqualTo(4));
            Assert.That(GeometriesMade(text), Is.EqualTo(4));
        }
    }

    // Each glyph's geometry is its outline where the fill path has it, so together they bound the same ink.
    [Test]
    public void TheGlyphGeometriesAreTheOutlinesOfTheFillPath()
    {
        using FormattedText text = TypefaceProvider.CreateText("Ag 吾輩、ffi", 64f, spacing: 3f);
        SKPath fill = text.GetFillPath();

        SKRect union = SKRect.Empty;
        int points = 0;
        foreach (Geometry.Resource geometry in text.ToGeometries())
        {
            SKPath path = geometry.GetCachedPath();
            points += path.PointCount;
            if (!path.IsEmpty)
                union = union.IsEmpty ? path.TightBounds : SKRect.Union(union, path.TightBounds);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(points, Is.EqualTo(fill.PointCount));
            Assert.That(union, Is.EqualTo(fill.TightBounds));
        }
    }

    private static int GeometriesMade(FormattedText text) =>
        ((List<Geometry.Resource>)s_pathList.GetValue(text)!).Count;

    // Regression: re-measuring in place reuses the per-glyph slot without bumping Version, so before the
    // fix the Version-keyed path cache kept returning the previous glyph (narrow 'I' after switching to 'W').
    [Test]
    public void ReMeasure_ReusingGlyphSlot_RebuildsCachedGeometryPath()
    {
        using FormattedText text = TypefaceProvider.CreateText("I", 64f);

        // Populate the cache for the narrow glyph 'I'.
        Geometry.Resource glyph = text.ToGeometries()[0];
        Rect narrowBounds = glyph.Bounds;

        // A single-codepoint re-measure reuses slot 0 in place; the outline is now the much wider 'W'.
        text.Text = "W";
        Geometry.Resource reused = text.ToGeometries()[0];
        Assert.That(
            reused,
            Is.SameAs(glyph),
            "single-codepoint re-measure should reuse the slot in place (the stale-cache precondition)."
        );

        Rect wideBounds = reused.Bounds;

        // Ground truth: a freshly built FormattedText for 'W' has no stale cache to confuse it.
        using FormattedText reference = TypefaceProvider.CreateText("W", 64f);
        Rect referenceBounds = reference.ToGeometries()[0].Bounds;

        Assert.That(
            wideBounds.Width,
            Is.GreaterThan(narrowBounds.Width),
            "after re-measure the cached path must reflect the wider 'W', not the stale 'I'."
        );
        Assert.That(
            wideBounds.Width,
            Is.EqualTo(referenceBounds.Width).Within(0.01),
            "the reused slot's cached path must match a freshly measured 'W'."
        );
        Assert.That(
            wideBounds.Height,
            Is.EqualTo(referenceBounds.Height).Within(0.01),
            "the reused slot's cached path must match a freshly measured 'W'."
        );
    }

    // Version keys the render nodes' (resource, Version) snapshots as well as the path cache, so the bump
    // SetSKPath performs has to stay one per reassignment.
    [Test]
    public void ReMeasure_ReusingGlyphSlot_BumpsVersionExactlyOncePerReassignment()
    {
        using FormattedText text = TypefaceProvider.CreateText("I", 64f);
        Geometry.Resource glyph = text.ToGeometries()[0];
        int before = glyph.Version;

        text.Text = "W";
        Geometry.Resource reused = text.ToGeometries()[0];
        int afterFirst = reused.Version;

        text.Text = "I";
        int afterSecond = text.ToGeometries()[0].Version;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reused, Is.SameAs(glyph));
            Assert.That(afterFirst, Is.EqualTo(before + 1));
            Assert.That(afterSecond, Is.EqualTo(before + 2));
        }
    }

    // The stroke-path cache shares the same Version gate; invalidation must clear it too.
    [Test]
    public void ReMeasure_ReusingGlyphSlot_RebuildsCachedStrokePath()
    {
        using FormattedText text = TypefaceProvider.CreateText("I", 64f);
        using Pen.Resource pen = new Pen { Thickness = { Value = 4f }, Brush = { Value = Brushes.White } }.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager }
        );

        Geometry.Resource glyph = text.ToGeometries()[0];
        Rect narrowStroke = glyph.GetRenderBounds(pen);

        text.Text = "W";
        Geometry.Resource reused = text.ToGeometries()[0];
        Assert.That(
            reused,
            Is.SameAs(glyph),
            "single-codepoint re-measure should reuse the slot in place (the stale-cache precondition)."
        );

        Rect wideStroke = reused.GetRenderBounds(pen);

        using FormattedText reference = TypefaceProvider.CreateText("W", 64f);
        Rect referenceStroke = reference.ToGeometries()[0].GetRenderBounds(pen);

        Assert.That(
            wideStroke.Width,
            Is.GreaterThan(narrowStroke.Width),
            "the stroked render bounds must follow the new glyph, not the stale cached stroke path."
        );
        Assert.That(wideStroke.Width, Is.EqualTo(referenceStroke.Width).Within(0.01));
        Assert.That(
            wideStroke.Height,
            Is.EqualTo(referenceStroke.Height).Within(0.01),
            "the stroked render bounds height should also match a freshly measured glyph."
        );
    }

    // Render-node layer: GeometryRenderNode diffs on a captured (resource, Version) snapshot, so a slot
    // reuse keeping the same resource reference looks unchanged unless Version is bumped.
    [Test]
    public void ReMeasure_ReusingGlyphSlot_MarksGeometryRenderNodeChanged()
    {
        using FormattedText text = TypefaceProvider.CreateText("I", 64f);
        Geometry.Resource glyph = text.ToGeometries()[0];

        using var node = new GeometryRenderNode(glyph, null, null);
        Assert.That(
            node.Update(glyph, null, null),
            Is.False,
            "an unchanged geometry must not mark the render node dirty (baseline)."
        );

        text.Text = "W";
        Geometry.Resource reused = text.ToGeometries()[0];
        Assert.That(
            reused,
            Is.SameAs(glyph),
            "single-codepoint re-measure should reuse the slot in place (the stale-cache precondition)."
        );

        Assert.That(
            node.Update(reused, null, null),
            Is.True,
            "slot reuse must mark the render node changed so its rasterized cache tile is invalidated."
        );
        Assert.That(node.HasChanges, Is.True);
    }
}
