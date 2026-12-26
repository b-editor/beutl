using System.Text.Json.Nodes;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Media.Html;
using Beutl.Serialization;

namespace Beutl.Editor.Html;

/// <summary>
/// How an image or a video of a composition sits on the page, as a timeline can say it: how opaque it is, and the transform that puts
/// its picture where the browser puts it.
/// </summary>
/// <param name="Opacity">The opacity as a ratio; 1 is opaque.</param>
/// <param name="M11">The matrix that puts the picture in place, from the top left corner of the page, as <see cref="Matrix"/> holds it.</param>
internal sealed record HtmlMediaLayout(
    double Opacity,
    double M11,
    double M12,
    double M21,
    double M22,
    double M31,
    double M32
)
{
    // What a position or a size can differ by before it is a different layout: a hundredth of a pixel, and of a percent.
    private const double Tolerance = 0.01;

    /// <summary>Whether the picture is where it would be with no transform, no scaling and nothing else done to it.</summary>
    public bool IsDefault =>
        Opacity >= 1 - Tolerance / 100
        && Math.Abs(M11 - 1) < Tolerance / 100
        && Math.Abs(M22 - 1) < Tolerance / 100
        && Math.Abs(M12) < Tolerance / 100
        && Math.Abs(M21) < Tolerance / 100
        && Math.Abs(M31) < Tolerance
        && Math.Abs(M32) < Tolerance;

    /// <summary>Puts the opacity and the transform on a drawable that draws the picture at the size it has.</summary>
    public void ApplyTo(Drawable drawable)
    {
        ArgumentNullException.ThrowIfNull(drawable);
        ApplyOpacityTo(drawable);
        ApplyTransformTo(drawable);
    }

    /// <summary>
    /// Keeps the layout on the clip beside a picture, which is switched off and draws nothing (<see cref="HtmlCompositionElements"/>):
    /// what the picture has and this clip has not is what a person made of it.
    /// </summary>
    public void KeepOn(HtmlClip tie)
    {
        ArgumentNullException.ThrowIfNull(tie);
        ApplyOpacityTo(tie);
        KeepTransformOn(tie);
    }

    // Switched off: the page draws the clip where it belongs, should a person switch it on.
    private void KeepTransformOn(HtmlClip tie) => tie.Transform.Value = CreateTransform(isEnabled: false);

    /// <summary>
    /// Puts a picture that is another one now where the page puts it. An opacity or a transform that is not as <paramref name="tie"/>,
    /// the clip beside the picture, keeps it is what a person made of it, and stays. The clip keeps only what the picture was given, so
    /// that a person's value that the page happens to give a later picture is still theirs.
    /// </summary>
    /// <returns>Whether the page's word was taken for either of the two.</returns>
    public bool ReplaceOn(Drawable picture, HtmlClip tie)
    {
        ArgumentNullException.ThrowIfNull(picture);
        ArgumentNullException.ThrowIfNull(tie);
        bool opacity = KeepsOpacity(picture, tie);
        bool transform = KeepsTransform(picture, tie);
        if (opacity)
        {
            ApplyOpacityTo(picture);
            ApplyOpacityTo(tie);
        }

        if (transform)
        {
            ApplyTransformTo(picture);
            KeepTransformOn(tie);
        }

        return opacity || transform;
    }

    /// <summary>Whether the opacity of <paramref name="picture"/> is still the one <paramref name="tie"/> keeps.</summary>
    internal static bool KeepsOpacity(Drawable picture, HtmlClip tie) =>
        picture.Opacity.Expression is null && picture.Opacity.Value == tie.Opacity.Value;

    /// <summary>Whether the transform of <paramref name="picture"/> is still the one <paramref name="tie"/> keeps.</summary>
    internal static bool KeepsTransform(Drawable picture, HtmlClip tie) =>
        picture.Transform is { Expression: null, Value: TransformGroup { IsEnabled.Value: true } now }
        && tie.Transform.Value is TransformGroup kept
        && JsonNode.DeepEquals(ChildrenOf(now), ChildrenOf(kept));

    // With their keyframes, expressions and switches, so that any of a person's tells.
    private static JsonNode? ChildrenOf(TransformGroup group) =>
        HtmlCompositionSync.WithoutIds(CoreSerializer.SerializeToJsonObject(group)[nameof(TransformGroup.Children)]);

    private void ApplyOpacityTo(Drawable drawable) =>
        drawable.Opacity.Value = Opacity < 1 - Tolerance / 100 ? (float)(Math.Clamp(Opacity, 0, 1) * 100) : 100;

    // Always a group of its own, and not other items in the one that is there: history puts a value back whatever came after it, and cannot take
    // an item out of a list where a change that it did not record has put others.
    private void ApplyTransformTo(Drawable drawable) => drawable.Transform.Value = CreateTransform(isEnabled: true);

    private TransformGroup CreateTransform(bool isEnabled)
    {
        var group = new TransformGroup { IsEnabled = { Value = isEnabled } };
        bool noTurn = Math.Abs(M12) < Tolerance / 100 && Math.Abs(M21) < Tolerance / 100;
        if (noTurn)
        {
            // The offset first: a group applies its last item first, so the picture is scaled where it is and moved after.
            if (Math.Abs(M31) >= Tolerance || Math.Abs(M32) >= Tolerance)
            {
                group.Children.Add(new TranslateTransform((float)M31, (float)M32));
            }

            if (Math.Abs(M11 - 1) >= Tolerance / 100 || Math.Abs(M22 - 1) >= Tolerance / 100)
            {
                group.Children.Add(new ScaleTransform((float)(M11 * 100), (float)(M22 * 100)));
            }
        }
        else
        {
            group.Children.Add(
                new MatrixTransform(new Matrix((float)M11, (float)M12, (float)M21, (float)M22, (float)M31, (float)M32))
            );
        }

        return group;
    }

    /// <summary>
    /// Works out how an element that the browser has laid out is drawn by Beutl: the picture at its own size, centered in the scene as a
    /// drawable is, then moved, scaled and turned to where the browser puts it.
    /// </summary>
    /// <param name="measure">What the browser says of the element.</param>
    /// <param name="naturalWidth">The width of the picture as Beutl draws it, in pixels.</param>
    /// <param name="naturalHeight">The height of the picture as Beutl draws it, in pixels.</param>
    /// <param name="pageWidth">The width of the page, which is drawn centered in the scene by its own element.</param>
    /// <param name="pageHeight">The height of the page.</param>
    /// <param name="dropped">Why the layout cannot be carried, when it cannot.</param>
    /// <returns>The layout, or null when <paramref name="dropped"/> says why not.</returns>
    public static HtmlMediaLayout? Compute(
        HtmlClipMeasure measure,
        double naturalWidth,
        double naturalHeight,
        double pageWidth,
        double pageHeight,
        out string? dropped
    )
    {
        ArgumentNullException.ThrowIfNull(measure);
        dropped = null;
        if (naturalWidth <= 0 || naturalHeight <= 0)
        {
            dropped = "the size of its picture is not known";
            return null;
        }

        if (measure.Matrix.Count != 6 || measure.Content.Count != 4)
        {
            dropped = "the browser did not say where it is";
            return null;
        }

        double cx = measure.Content[0],
            cy = measure.Content[1],
            cw = measure.Content[2],
            ch = measure.Content[3];
        if (cw <= 0 || ch <= 0)
        {
            dropped = "it has no room for its picture";
            return null;
        }

        // Where the picture is inside the content box, counted from the top left corner of the border box.
        double dx,
            dy,
            dw,
            dh;
        switch (measure.ObjectFit)
        {
            case "fill":
            case "":
                (dx, dy, dw, dh) = (cx, cy, cw, ch);
                break;
            case "contain" when IsCentered(measure.ObjectPosition):
            {
                double scale = Math.Min(cw / naturalWidth, ch / naturalHeight);
                dw = naturalWidth * scale;
                dh = naturalHeight * scale;
                dx = cx + ((cw - dw) / 2);
                dy = cy + ((ch - dh) / 2);
                break;
            }

            default:
                dropped =
                    $"object-fit: {measure.ObjectFit}"
                    + (measure.ObjectFit == "contain" ? $" at {measure.ObjectPosition}" : string.Empty);
                return null;
        }

        double a = measure.Matrix[0],
            b = measure.Matrix[1],
            c = measure.Matrix[2],
            d = measure.Matrix[3],
            e = measure.Matrix[4],
            f = measure.Matrix[5];
        double sx = dw / naturalWidth,
            sy = dh / naturalHeight;

        // A point (u, v) of the picture is at (dx + u sx, dy + v sy) of the border box, and the browser's matrix takes that to the page.
        double m11 = a * sx,
            m12 = b * sx,
            m21 = c * sy,
            m22 = d * sy;
        double atX = (a * dx) + (c * dy) + e;
        double atY = (b * dx) + (d * dy) + f;

        // Beutl draws the picture centered in the scene and turns it about its own center, and the page is centered in the scene too,
        // so what is left to say is the offset from the center of the picture to where the browser puts it.
        double ox = naturalWidth / 2,
            oy = naturalHeight / 2;
        double m31 = atX + (ox * m11) + (oy * m21) - (pageWidth / 2);
        double m32 = atY + (ox * m12) + (oy * m22) - (pageHeight / 2);
        return new HtmlMediaLayout(Math.Clamp(measure.Opacity, 0, 1), m11, m12, m21, m22, m31, m32);
    }

    // The default position of a picture in its box; the computed value says so in percent, or in pixels where the box fits it exactly.
    private static bool IsCentered(string position) =>
        string.IsNullOrWhiteSpace(position) || position.Trim() is "50% 50%" or "center center" or "center";

    /// <summary>Whether two layouts put the picture in the same place, as far as anyone can see.</summary>
    public bool Matches(HtmlMediaLayout other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Math.Abs(Opacity - other.Opacity) < Tolerance / 10
            && Math.Abs(M11 - other.M11) < Tolerance / 10
            && Math.Abs(M12 - other.M12) < Tolerance / 10
            && Math.Abs(M21 - other.M21) < Tolerance / 10
            && Math.Abs(M22 - other.M22) < Tolerance / 10
            && Math.Abs(M31 - other.M31) < Tolerance * 5
            && Math.Abs(M32 - other.M32) < Tolerance * 5;
    }
}
