using System.Text;

namespace Beutl.RemoteControl;

// What a device is called comes from the device or from Beutl Web, and is shown beside the code that users compare
// because they trust neither yet. So a name stays one short line that cannot pass for anything else.
public static class RemoteLabel
{
    public const int MaxLength = 100;

    public static string Clean(string value)
    {
        var text = new StringBuilder();
        foreach (char c in value)
        {
            if (IsDirection(c)) continue;
            char next = char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c;
            // Spaces in a row could push the rest onto a line of its own.
            if (char.IsWhiteSpace(next) && (text.Length == 0 || char.IsWhiteSpace(text[^1]))) continue;
            if (text.Length == MaxLength) break;
            text.Append(next);
        }
        if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text.Length--;
        return text.ToString().TrimEnd();
    }

    // Marks, embeddings, overrides and isolates, which can show text in another order than it has.
    private static bool IsDirection(char c)
        => c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');
}
