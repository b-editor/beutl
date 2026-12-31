namespace Beutl.Media;

// How the computer that asks for an export knows its fonts. Every system reads the families and the weights of a font in its own way,
// and has a default font of its own. Faces has the names of the faces by their PostScript names, which all systems read alike.
internal sealed record ExportFonts(
    IReadOnlyDictionary<string, Typeface> Faces, FontFamily Default, FontFamily[] Fallback, FontFamily? Emoji);
