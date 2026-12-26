using Beutl.Media.Decoding;

namespace Beutl.Editor.Services;

// How the element adder tells what a file is from its extension, for whatever has to sort files the way it will.
internal static class MediaFileMatcher
{
    // The file browser's still images as globs; shared by the image picker and file imports.
    internal static readonly string[] ImagePatterns = DecoderFileExtensions
        .Image.Select(extension => $"*{extension}")
        .ToArray();

    public static bool Matches(string file, IEnumerable<string> extensions) =>
        extensions
            .Select(DecoderFileExtensions.Normalize)
            .Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    public static bool IsImage(string file) => Matches(file, ImagePatterns);
}
