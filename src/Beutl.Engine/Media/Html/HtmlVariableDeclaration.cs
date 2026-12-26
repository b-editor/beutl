using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Beutl.Media.Html;

/// <summary>A variable a page declares in a <c>data-composition-variables</c> attribute, as HyperFrames defines it.</summary>
/// <param name="Id">The name the page reads the value by.</param>
/// <param name="Type">
/// <c>string</c>, <c>number</c>, <c>color</c>, <c>boolean</c>, <c>enum</c>, <c>font</c> or <c>image</c>, in lower case;
/// whatever else a page writes is kept as it is.
/// </param>
/// <param name="Label">The name to show, or null when the page gives none.</param>
/// <param name="Default">The value the page uses when none is set, or null when it declares none.</param>
public sealed record HtmlVariableDeclaration(string Id, string Type, string? Label, JsonElement? Default)
{
    private static readonly Regex s_attribute = new(
        "data-composition-variables\\s*=\\s*(?:\"(?<double>[^\"]*)\"|'(?<single>[^']*)')",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2)
    );

    /// <summary>Reads the declarations out of the markup of a page, without running it.</summary>
    /// <remarks>
    /// Variables a script declares while it runs are not seen; a page that declares them in its markup, as
    /// HyperFrames compositions do, is. A variable declared twice keeps its first declaration.
    /// </remarks>
    public static IReadOnlyList<HtmlVariableDeclaration> ReadMarkup(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var found = new List<string>();
        try
        {
            foreach (Match match in s_attribute.Matches(html))
            {
                string value = match.Groups["double"].Success
                    ? match.Groups["double"].Value
                    : match.Groups["single"].Value;
                found.Add(WebUtility.HtmlDecode(value));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // A page that large and odd is read for what was found so far.
        }

        return Parse(found);
    }

    /// <summary>Reads the declarations of the HTML file at <paramref name="path"/>, or none when it cannot be read.</summary>
    public static IReadOnlyList<HtmlVariableDeclaration> ReadFile(string path)
    {
        try
        {
            return ReadMarkup(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return [];
        }
    }

    /// <summary>Reads declarations from the text of <c>data-composition-variables</c> attributes, each a JSON array.</summary>
    public static IReadOnlyList<HtmlVariableDeclaration> Parse(IEnumerable<string> attributes)
    {
        var result = new List<HtmlVariableDeclaration>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string attribute in attributes)
        {
            if (string.IsNullOrWhiteSpace(attribute))
            {
                continue;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(attribute);
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement entry in document.RootElement.EnumerateArray())
                {
                    if (
                        entry.ValueKind != JsonValueKind.Object
                        || !entry.TryGetProperty("id", out JsonElement id)
                        || id.ValueKind != JsonValueKind.String
                        || id.GetString() is not { Length: > 0 } name
                        || !seen.Add(name)
                    )
                    {
                        continue;
                    }

                    string type =
                        entry.TryGetProperty("type", out JsonElement t) && t.ValueKind == JsonValueKind.String
                            ? t.GetString()!.Trim().ToLowerInvariant()
                            : "string";
                    string? label =
                        entry.TryGetProperty("label", out JsonElement l) && l.ValueKind == JsonValueKind.String
                            ? l.GetString()
                            : null;
                    JsonElement? defaultValue = entry.TryGetProperty("default", out JsonElement d) ? d.Clone() : null;
                    result.Add(new HtmlVariableDeclaration(name, type, label, defaultValue));
                }
            }
            catch (JsonException)
            {
                // An attribute that is not JSON declares nothing.
            }
        }

        return result;
    }
}
