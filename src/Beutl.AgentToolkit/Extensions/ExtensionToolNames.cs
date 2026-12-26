using System.Text;

namespace Beutl.AgentToolkit.Extensions;

// How the servers list the tools of extensions: under a prefix that Beutl makes from the extension, so that tools of different
// extensions, and of an extension and Beutl itself, do not share a name.
internal static class ExtensionToolNames
{
    // The longest tool name MCP allows, which McpToolDefinition also keeps to.
    public const int MaxLength = 128;

    // The longest capabilities line get_started shows.
    public const int MaxCapabilitiesLength = 300;

    // The ID of the package that holds the extension, which stays the same across its versions, or the extension's own name
    // when it is not from a package, with every character a tool name cannot hold replaced by '_'.
    public static string CreatePrefix(string? packageId, string? extensionName, Type extensionType)
    {
        string source =
            !string.IsNullOrWhiteSpace(packageId) ? packageId
            : !string.IsNullOrWhiteSpace(extensionName) ? extensionName
            : extensionType.Name;

        var prefix = new StringBuilder(source.Trim());
        for (int i = 0; i < prefix.Length; i++)
        {
            char c = prefix[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))
                prefix[i] = '_';
        }

        return prefix.ToString();
    }

    // The name the tool is listed under: the declared name after "<prefix>.", unless it already starts so. Null when
    // that is longer than a tool name can be.
    public static string? Compose(string prefix, string declaredName)
    {
        string listed = declaredName.StartsWith(prefix + ".", StringComparison.Ordinal)
            ? declaredName
            : prefix + "." + declaredName;
        return listed.Length <= MaxLength ? listed : null;
    }

    // One short line: the extension's own text with its line breaks and runs of spaces made single spaces, cut when long.
    public static string? NormalizeCapabilities(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        string line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= MaxCapabilitiesLength ? line : line[..(MaxCapabilitiesLength - 1)] + "\u2026";
    }
}
