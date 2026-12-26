using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using SkiaSharp;
using BundledFontCatalog = Beutl.Media.BundledFontCatalog;

namespace Beutl.Controls.Styling;

// The CJK families of the UI, each of which is one variable font. Avalonia 12.2 draws a variable font that an application
// brings only at its default weight, but it does read the weight that a system font is set to. So each weight goes in as a
// system font that Skia has set. Once Avalonia picks the weight itself (AvaloniaUI/Avalonia#22665), resm: URIs will do.
internal sealed class VariableFontCollection : FontCollectionBase
{
    internal const string Source = "fonts:Beutl";

    private static readonly SKFourByteTag s_weightAxis = new('w', 'g', 'h', 't');
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SKTypeface?> _fonts = [];
    private readonly HashSet<(string FamilyName, FontWeight Weight)> _faces = [];

    public override Uri Key { get; } = new(Source);

    public override bool TryGetGlyphTypeface(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface
    )
    {
        AddFace(familyName, weight);
        return base.TryGetGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface);
    }

    // The weights are those that Noto Sans, the UI's Latin font, has a file for. The base class picks the nearest of them
    // in the same way, and simulates what they lack.
    private void AddFace(string familyName, FontWeight weight)
    {
        weight = weight switch
        {
            <= FontWeight.Normal => FontWeight.Normal,
            <= FontWeight.Medium => FontWeight.Medium,
            <= FontWeight.SemiBold => FontWeight.SemiBold,
            _ => FontWeight.Bold,
        };
        lock (_gate)
        {
            if (!_faces.Add((familyName, weight)) || GetFont(familyName) is not { } font)
                return;

            ReadOnlySpan<SKFontVariationPositionCoordinate> position =
            [
                new() { Axis = s_weightAxis, Value = (float)weight },
            ];
            if (font.Clone(position) is not { } face)
                return;

            object typeface = CreateSkiaTypeface(
                face,
                FontSimulations.None,
                FontSimulations.None,
                FontStyle.Normal,
                weight,
                FontStretch.Normal,
                ownsTypeface: true,
                mayBeNamedInstance: true
            );
            TryAddGlyphTypeface(new GlyphTypeface((IPlatformTypeface)typeface));
        }
    }

    private SKTypeface? GetFont(string familyName)
    {
        if (!_fonts.TryGetValue(familyName, out SKTypeface? font))
        {
            using Stream? stream = BundledFontCatalog.GetVariableFontResource(familyName) is { } resource
                ? Assembly.Load(BundledFontCatalog.AssemblyName).GetManifestResourceStream(resource)
                : null;
            font = stream is null ? null : SKTypeface.FromStream(stream);
            _fonts.Add(familyName, font);
        }

        return font;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("Avalonia.Skia.SkiaTypeface, Avalonia.Skia")]
    private static extern object CreateSkiaTypeface(
        SKTypeface typeface,
        FontSimulations fontSimulations,
        FontSimulations platformSimulations,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        bool ownsTypeface,
        bool mayBeNamedInstance
    );
}
