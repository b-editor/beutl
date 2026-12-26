using Beutl.Graphics;

namespace Beutl.Media.Html;

/// <summary>What a page says of one of its top-level timed clips at a time.</summary>
/// <param name="PaintOrder">
/// Where the browser paints the clip among the clips of the page: 1 for the lowest, and a greater number is painted above a smaller one;
/// 0 for a clip that the page has and that paints nothing, where it does not matter.
/// </param>
/// <param name="Style">What the clip's style does to what is behind it; null where the page was not asked, or cannot say.</param>
public sealed record HtmlClipPaintInfo(int PaintOrder, HtmlClipStyle? Style = null);

/// <summary>What the style of a clip says about what is behind it, as the browser computes it at a time.</summary>
/// <param name="MixBlendMode">The <c>mix-blend-mode</c> of the clip's element, such as <c>multiply</c>; <c>normal</c> when it has none.</param>
/// <param name="BackdropFilter">The <c>backdrop-filter</c> of the clip's element, such as <c>blur(8px)</c>; empty when it has none.</param>
/// <param name="Opacity">The opacity of the clip's element, with that of what it is inside, from 0 to 1.</param>
/// <param name="Box">The border box of the clip's element in CSS pixels of the page.</param>
/// <param name="Radii">
/// The corner radii of the box in CSS pixels, as <c>[horizontal, vertical]</c> of the top left, top right, bottom right and bottom left
/// corners: eight numbers, or none for square corners.
/// </param>
/// <param name="StackingContext">Whether the element is a stacking context: what is in it blends inside it.</param>
/// <param name="BackdropRoot">Whether the element is a backdrop root: what is in it filters the backdrop inside it.</param>
/// <param name="ShapedBox">
/// Whether the element's area is not the rectangle of its box in the pixels of the page: it is turned, skewed, scaled (by its transform, its
/// scale property or a zoom) or in 3D, or clipped or masked. A translation is not. What is written in the page's pixels (a blur, the radii of
/// the corners) would not be the same pixels against a scaled box.
/// </param>
/// <param name="DescendantBlend">Whether something in the clip, and not its element, has a <c>mix-blend-mode</c>.</param>
/// <param name="DescendantBackdrop">Whether something in the clip, and not its element, has a <c>backdrop-filter</c>.</param>
public sealed record HtmlClipStyle(
    string MixBlendMode,
    string BackdropFilter,
    double Opacity,
    Rect Box,
    IReadOnlyList<double> Radii,
    bool StackingContext,
    bool BackdropRoot,
    bool ShapedBox,
    bool DescendantBlend,
    bool DescendantBackdrop
);
