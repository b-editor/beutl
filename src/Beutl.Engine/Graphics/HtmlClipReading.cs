using System.Globalization;
using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.Media.Html;

namespace Beutl.Graphics;

/// <summary>How the style of a clip reads what is behind it, and who gives it that where the page cannot.</summary>
internal enum HtmlReadKind
{
    /// <summary>The page reads nothing that its own render lacks: the clip needs nothing.</summary>
    None,

    /// <summary>
    /// The <c>mix-blend-mode</c> and the <c>backdrop-filter</c> of the clip's element are Beutl's blend mode and a filter of the backdrop
    /// that Beutl draws under the clip's picture, so what is behind the clip is read where it is.
    /// </summary>
    Mapped,

    /// <summary>The page draws the clip over a copy of what is behind it, because what the clip reads has no Beutl equivalent.</summary>
    LastResort,
}

/// <summary>The area that the <c>backdrop-filter</c> of an element covers: its border box, with the radii of its corners.</summary>
/// <param name="TopLeft">The radius of the top left corner, which is the same across and down.</param>
internal readonly record struct HtmlClipShape(
    float X,
    float Y,
    float Width,
    float Height,
    float TopLeft,
    float TopRight,
    float BottomRight,
    float BottomLeft
)
{
    public Rect Box => new(X, Y, Width, Height);

    public bool IsRounded => TopLeft > 0 || TopRight > 0 || BottomRight > 0 || BottomLeft > 0;

    public CornerRadius Radii => new(TopLeft, TopRight, BottomRight, BottomLeft);
}

/// <summary>What the style of a clip reads of what is behind it, and what Beutl does about it.</summary>
/// <param name="Kind">Who gives the clip what is behind it.</param>
/// <param name="Blend">The Beutl blend mode that the clip's picture is drawn with; null when the page's blend is normal.</param>
/// <param name="Backdrop">The <c>backdrop-filter</c> of the clip's element, as the browser computes it; empty for none.</param>
/// <param name="BackdropOpacity">How much of the filtered backdrop shows: the opacity of the element and of what it is inside.</param>
/// <param name="Shape">Where the filtered backdrop shows.</param>
internal readonly record struct HtmlClipReading(
    HtmlReadKind Kind,
    BlendMode? Blend,
    string Backdrop,
    float BackdropOpacity,
    HtmlClipShape Shape
)
{
    public static HtmlClipReading None => default;

    /// <summary>
    /// Whether the clip's picture is blended with what is behind it as a whole, so that it is a part of its own: a clip above it in the
    /// part would be blended as well.
    /// </summary>
    public bool BlendsPicture => Kind == HtmlReadKind.Mapped && Blend is { } blend && blend != BlendMode.SrcOver;

    public bool HasBackdrop => Kind == HtmlReadKind.Mapped && Backdrop.Length > 0;
}

/// <summary>One function of a <c>backdrop-filter</c>, in the units Beutl's effects take.</summary>
internal enum HtmlBackdropKind
{
    /// <summary>The value is the standard deviation in pixels.</summary>
    Blur,

    /// <summary>The value is the factor; 1 leaves the colors as they are.</summary>
    Brightness,

    /// <summary>The value is the factor; 1 leaves the colors as they are.</summary>
    Saturate,

    /// <summary>The value is how much, from 0 to 1.</summary>
    Grayscale,

    /// <summary>The value is the angle in degrees.</summary>
    HueRotate,

    /// <summary>The value is how much, from 0 to 1.</summary>
    Invert,

    /// <summary>The value is how much of the backdrop stays, from 0 to 1.</summary>
    Opacity,
}

internal readonly record struct HtmlBackdropFunction(HtmlBackdropKind Kind, double Value);

/// <summary>
/// What of the CSS that reads what is behind an element has an equivalent in Beutl, and which clips need what. The browser gives the
/// values as it computes them, so a function is a name and arguments in a form that is the same for every page.
/// </summary>
internal static class HtmlCssMapping
{
    // Elliptical corners, where a radius across and a radius down differ by more than this many pixels, are not a corner of Beutl's.
    private const float EllipseTolerance = 0.5f;

    /// <summary>Says what the clip needs, from what the page says its style does.</summary>
    public static HtmlClipReading Classify(HtmlClipStyle style)
    {
        bool rootBlend = style.MixBlendMode is { Length: > 0 } and not "normal";
        bool rootBackdrop = IsSet(style.BackdropFilter);

        // What is in the clip reads outside it only where its element lets it out: a blend stays in a stacking context, and a backdrop
        // filter stays in a backdrop root. What gets out reads the backdrop, and no Beutl equivalent of that belongs to a clip's picture.
        bool deepBlend = style.DescendantBlend && !style.StackingContext;
        bool deepBackdrop = style.DescendantBackdrop && !style.BackdropRoot;

        if (!rootBlend && !rootBackdrop && !deepBlend && !deepBackdrop)
        {
            return HtmlClipReading.None;
        }

        float opacity = (float)Math.Clamp(style.Opacity, 0, 1);
        HtmlClipShape shape = default;
        if (deepBlend || deepBackdrop)
        {
            return new HtmlClipReading(HtmlReadKind.LastResort, null, "", opacity, shape);
        }

        BlendMode? blend = null;
        if (rootBlend)
        {
            if (!TryMapBlendMode(style.MixBlendMode, out BlendMode mapped))
            {
                return new HtmlClipReading(HtmlReadKind.LastResort, null, "", opacity, shape);
            }

            blend = mapped;
        }

        if (rootBackdrop)
        {
            if (
                style.ShapedBox
                || !TryParseBackdropFilter(style.BackdropFilter, out _)
                || !TryGetShape(style, out shape)
            )
            {
                return new HtmlClipReading(HtmlReadKind.LastResort, null, "", opacity, default);
            }
        }

        return new HtmlClipReading(
            HtmlReadKind.Mapped,
            blend,
            rootBackdrop ? style.BackdropFilter : "",
            opacity,
            shape
        );
    }

    /// <summary>The Beutl blend mode of a <c>mix-blend-mode</c>; false for <c>plus-darker</c> and for what is not known.</summary>
    public static bool TryMapBlendMode(string css, out BlendMode mode)
    {
        BlendMode? mapped = css.Trim().ToLowerInvariant() switch
        {
            "normal" => BlendMode.SrcOver,
            "multiply" => BlendMode.Multiply,
            "screen" => BlendMode.Screen,
            "overlay" => BlendMode.Overlay,
            "darken" => BlendMode.Darken,
            "lighten" => BlendMode.Lighten,
            "color-dodge" => BlendMode.ColorDodge,
            "color-burn" => BlendMode.ColorBurn,
            "hard-light" => BlendMode.HardLight,
            "soft-light" => BlendMode.SoftLight,
            "difference" => BlendMode.Difference,
            "exclusion" => BlendMode.Exclusion,
            "hue" => BlendMode.Hue,
            "saturation" => BlendMode.Saturation,
            "color" => BlendMode.Color,
            "luminosity" => BlendMode.Luminosity,
            "plus-lighter" => BlendMode.Plus,
            _ => null,
        };

        mode = mapped ?? BlendMode.SrcOver;
        return mapped is not null;
    }

    /// <summary>
    /// Reads the functions of a <c>backdrop-filter</c> that Beutl has an effect for: <c>blur</c>, <c>brightness</c>, <c>saturate</c>,
    /// <c>grayscale</c>, <c>hue-rotate</c>, <c>invert</c> and <c>opacity</c>. False for any other function, such as <c>sepia</c>,
    /// <c>contrast</c>, <c>drop-shadow</c> or <c>url()</c>, and for a value that does not read.
    /// </summary>
    public static bool TryParseBackdropFilter(string css, out List<HtmlBackdropFunction> functions)
    {
        functions = [];
        string text = css.Trim();
        if (!IsSet(text))
        {
            return false;
        }

        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= text.Length)
            {
                break;
            }

            int nameStart = i;
            while (i < text.Length && (char.IsAsciiLetter(text[i]) || text[i] == '-'))
            {
                i++;
            }

            if (i == nameStart || i >= text.Length || text[i] != '(')
            {
                return false;
            }

            string name = text[nameStart..i].ToLowerInvariant();
            int depth = 0;
            int argumentStart = i + 1;
            int end = -1;
            for (; i < text.Length; i++)
            {
                if (text[i] == '(')
                {
                    depth++;
                }
                else if (text[i] == ')' && --depth == 0)
                {
                    end = i;
                    break;
                }
            }

            if (end < 0)
            {
                return false;
            }

            string argument = text[argumentStart..end].Trim();
            i = end + 1;
            if (!TryParseFunction(name, argument, out HtmlBackdropFunction function))
            {
                return false;
            }

            functions.Add(function);
        }

        return functions.Count > 0;
    }

    // The browser works on the values of the page, which are encoded, and Beutl on light, which is linear. A gamma of this, before and
    // after the functions, puts them on the values that the browser's work: a plain power, which is a little off the curve of sRGB in the
    // darkest tones and the same elsewhere.
    private const float EncodingGamma = 2.2f;

    /// <summary>
    /// The effects that do what the functions do, in order, as a group that a private resource can be made of, on the encoded values of
    /// the backdrop where the functions are not ones of the alpha channel alone, since that is what a browser applies them to.
    /// </summary>
    public static FilterEffect CreateEffect(IReadOnlyList<HtmlBackdropFunction> functions)
    {
        var group = new FilterEffectGroup();
        bool encoded = functions.Any(static function => function.Kind != HtmlBackdropKind.Opacity);
        if (encoded)
        {
            group.Children.Add(new Gamma { Amount = { Value = EncodingGamma * 100f } });
        }

        foreach (HtmlBackdropFunction function in functions)
        {
            float value = (float)function.Value;
            group.Children.Add(
                function.Kind switch
                {
                    HtmlBackdropKind.Blur => new Blur { Sigma = { Value = new Size(value, value) } },
                    HtmlBackdropKind.Brightness => new Brightness { Amount = { Value = value * 100f } },
                    HtmlBackdropKind.Saturate => new Saturate { Amount = { Value = value * 100f } },
                    // The two have the same weights of red, green and blue, so a grayscale is a saturation that is as much less.
                    HtmlBackdropKind.Grayscale => new Saturate
                    {
                        Amount = { Value = (1f - Math.Clamp(value, 0f, 1f)) * 100f },
                    },
                    HtmlBackdropKind.HueRotate => new HueRotate { Angle = { Value = value } },
                    HtmlBackdropKind.Invert => new Invert { Amount = { Value = Math.Clamp(value, 0f, 1f) * 100f } },
                    HtmlBackdropKind.Opacity => new OpacityEffect
                    {
                        Opacity = { Value = Math.Clamp(value, 0f, 1f) * 100f },
                    },
                    _ => throw new ArgumentOutOfRangeException(nameof(functions)),
                }
            );
        }

        if (encoded)
        {
            group.Children.Add(new Gamma { Amount = { Value = 100f / EncodingGamma } });
        }

        return group;
    }

    private static bool IsSet(string css) => css.Length > 0 && !css.Equals("none", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseFunction(string name, string argument, out HtmlBackdropFunction function)
    {
        function = default;
        switch (name)
        {
            case "blur":
                if (!TryLength(argument, out double sigma) || sigma < 0)
                {
                    return false;
                }

                function = new HtmlBackdropFunction(HtmlBackdropKind.Blur, sigma);
                return true;
            case "hue-rotate":
                if (!TryAngle(argument, out double degrees))
                {
                    return false;
                }

                function = new HtmlBackdropFunction(HtmlBackdropKind.HueRotate, degrees);
                return true;
        }

        HtmlBackdropKind? kind = name switch
        {
            "brightness" => HtmlBackdropKind.Brightness,
            "saturate" => HtmlBackdropKind.Saturate,
            "grayscale" => HtmlBackdropKind.Grayscale,
            "invert" => HtmlBackdropKind.Invert,
            "opacity" => HtmlBackdropKind.Opacity,
            _ => null,
        };
        if (kind is null || !TryAmount(argument, out double amount) || amount < 0)
        {
            return false;
        }

        function = new HtmlBackdropFunction(kind.Value, amount);
        return true;
    }

    // A number, or a percentage that is that many hundredths; a function with no argument is its default, which is 1.
    private static bool TryAmount(string text, out double value)
    {
        if (text.Length == 0)
        {
            value = 1;
            return true;
        }

        bool percent = text.EndsWith('%');
        if (
            !double.TryParse(percent ? text[..^1] : text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || !double.IsFinite(value)
        )
        {
            return false;
        }

        if (percent)
        {
            value /= 100;
        }

        return true;
    }

    private static bool TryLength(string text, out double pixels)
    {
        if (text.Length == 0)
        {
            pixels = 0;
            return true;
        }

        string number = text.EndsWith("px", StringComparison.OrdinalIgnoreCase) ? text[..^2] : text;
        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out pixels)
            && double.IsFinite(pixels);
    }

    private static bool TryAngle(string text, out double degrees)
    {
        degrees = 0;
        if (text.Length == 0)
        {
            return true;
        }

        (string unit, double toDegrees) = text switch
        {
            _ when text.EndsWith("deg", StringComparison.OrdinalIgnoreCase) => ("deg", 1d),
            _ when text.EndsWith("grad", StringComparison.OrdinalIgnoreCase) => ("grad", 0.9d),
            _ when text.EndsWith("rad", StringComparison.OrdinalIgnoreCase) => ("rad", 180d / Math.PI),
            _ when text.EndsWith("turn", StringComparison.OrdinalIgnoreCase) => ("turn", 360d),
            _ => ("", 1d),
        };
        string number = unit.Length > 0 ? text[..^unit.Length] : text;
        if (
            !double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || !double.IsFinite(value)
        )
        {
            return false;
        }

        degrees = value * toDegrees;
        return true;
    }

    // The box and the radii of the element, with the radii cut down as the browser does where two of them would meet.
    private static bool TryGetShape(HtmlClipStyle style, out HtmlClipShape shape)
    {
        shape = default;
        Rect box = style.Box;
        if (box.Width <= 0 || box.Height <= 0)
        {
            return false;
        }

        float topLeft = 0,
            topRight = 0,
            bottomRight = 0,
            bottomLeft = 0;
        if (style.Radii.Count == 8)
        {
            for (int corner = 0; corner < 4; corner++)
            {
                if (Math.Abs(style.Radii[corner * 2] - style.Radii[(corner * 2) + 1]) > EllipseTolerance)
                {
                    return false;
                }
            }

            topLeft = (float)style.Radii[0];
            topRight = (float)style.Radii[2];
            bottomRight = (float)style.Radii[4];
            bottomLeft = (float)style.Radii[6];

            float factor = 1;
            Scale(box.Width, topLeft + topRight, ref factor);
            Scale(box.Width, bottomLeft + bottomRight, ref factor);
            Scale(box.Height, topLeft + bottomLeft, ref factor);
            Scale(box.Height, topRight + bottomRight, ref factor);
            topLeft *= factor;
            topRight *= factor;
            bottomRight *= factor;
            bottomLeft *= factor;
        }

        shape = new HtmlClipShape(box.X, box.Y, box.Width, box.Height, topLeft, topRight, bottomRight, bottomLeft);
        return true;

        static void Scale(float side, float radii, ref float factor)
        {
            if (radii > side && radii > 0)
            {
                factor = Math.Min(factor, side / radii);
            }
        }
    }
}
