using System.Text;
using Beutl.Editor;

namespace Beutl.Services;

// The rules for the names and paths of files that phones send, attach and export.
internal static class RemoteFilePaths
{
    public static string RemoveInvalidCharacters(string name, string fallback)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string sanitized = new string(name.Where(character =>
            !char.IsControl(character) && !invalid.Contains(character)).ToArray()).Trim().TrimEnd('.');
        return sanitized.Length == 0 ? fallback : sanitized;
    }

    // The start of value that fits in maxBytes of UTF-8, without half a character at its end.
    public static string TruncateUtf8(string value, int maxBytes)
    {
        var builder = new StringBuilder();
        int used = 0;
        foreach (Rune rune in value.EnumerateRunes())
        {
            int length = rune.Utf8SequenceLength;
            if (used + length > maxBytes)
                break;
            builder.Append(rune.ToString());
            used += length;
        }
        return builder.ToString();
    }

    // The directory itself is not outside.
    public static bool IsOutside(string directory, string path)
    {
        string relative = Path.GetRelativePath(directory, path);
        return Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    // Whether path or a folder between it and root is a link. Path is below root.
    public static bool PassesThroughLink(string root, string path)
    {
        string current = root;
        foreach (string component in Path.GetRelativePath(root, path)
                     .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            if (ProjectAssetPaths.GetAttributes(current) is { } attributes
                && attributes.HasFlag(FileAttributes.ReparsePoint))
                return true;
        }
        return false;
    }
}
