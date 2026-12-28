namespace Beutl.Media;

// The four characters that name an axis or a feature of a font, such as "wdth" and "tnum".
internal static class OpenTypeTag
{
    public const string Weight = "wght";

    public static bool IsValid(string? tag)
        => tag is { Length: 4 } && tag.AsSpan().IndexOfAnyExceptInRange(' ', '~') < 0;

    public static void ThrowIfInvalid(string? tag, string paramName)
    {
        if (!IsValid(tag))
            throw new ArgumentException($"'{tag}' is not an OpenType tag, which has four printable ASCII characters.", paramName);
    }
}
