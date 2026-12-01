using Beutl.Media.Decoding;

namespace Beutl.Editor.Services;

// How the element adder tells what a file is from its extension, for whatever has to sort files the way it will.
internal static class MediaFileMatcher
{
    // SKEncodedImageFormat; shared by the image picker and file imports.
    internal static readonly string[] ImagePatterns =
    [
        "*.bmp", "*.gif", "*.ico", "*.jpg", "*.jpeg", "*.png", "*.svg", "*.wbmp", "*.webp",
        "*.pkm", "*.ktx", "*.astc", "*.dng", "*.heif", "*.avif"
    ];

    public static bool Matches(string file, IEnumerable<string> extensions)
        => extensions.Select(DecoderFileExtensions.Normalize).Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    public static bool IsImage(string file) => Matches(file, ImagePatterns);
}
