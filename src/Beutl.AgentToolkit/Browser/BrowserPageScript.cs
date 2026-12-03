using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;

namespace Beutl.AgentToolkit.Browser;

// Builds the scripts the browser tools run in a page, and reads what they answer. The page side is
// page-agent.js: one function that is sent whole with every call, so a page that has just loaded needs
// no setup. It keeps its element refs on the page's window.
internal static class BrowserPageScript
{
    private const string Resource = "Beutl.AgentToolkit.Browser.page-agent.js";

    private static readonly Lazy<string> s_library = new(LoadLibrary);

    // host is the site the access was allowed for. The script refuses to run on any other.
    internal static string Call(string operation, JsonObject arguments, string? host)
        => Build(operation, arguments, "null", host);

    // The caller's code becomes source of the call, since a page can forbid eval. As an expression its
    // value is returned; as a function body it returns what the code returns.
    //
    // Code that is source can close the function it is put in and run outside the library, past the library's
    // own check of the site. So the script's first statement is that check: on another site it throws before
    // anything the caller wrote is reached, whatever that text does to the rest of the script. The statement
    // calls nothing and reads only location, which no script can redeclare: a function the caller's text
    // declares is hoisted above it, so a name it called (Error, say) could be the caller's.
    internal static string Evaluate(string code, bool asExpression, int maxChars, string host)
        => "if(location.hostname!==" + JsonSerializer.Serialize(host) + ")throw \"The tab shows another site.\";\n"
           + Build("evaluate", new JsonObject { ["maxChars"] = maxChars },
               asExpression ? "async function(){return (\n" + code + "\n);}" : "async function(){\n" + code + "\n}", host);

    internal static string Library => s_library.Value;

    private static string Build(string operation, JsonObject arguments, string code, string? host)
        => "(" + s_library.Value + ")(" + JsonSerializer.Serialize(operation) + "," + arguments.ToJsonString() + ","
           + code + "," + (host is null ? "null" : JsonSerializer.Serialize(host)) + ")";

    // What the script answered, or the tool error it reported.
    internal static JsonElement Parse(string? raw)
    {
        if (!TryParse(raw, out JsonElement result))
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.BrowserScriptFailed,
                "The page returned no result. It may be loading, or it may not allow scripts.",
                null,
                "Call browser_read_page to see what the tab shows, then retry."));
        }

        return result;
    }

    // False when the engine returned nothing this script could have written, as it does for a script
    // that failed to parse.
    internal static bool TryParse(string? raw, out JsonElement result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        JsonElement root;
        try
        {
            // An engine hands the script's string back either as it is or as a JSON string literal.
            using JsonDocument outer = JsonDocument.Parse(raw);
            if (outer.RootElement.ValueKind == JsonValueKind.String)
            {
                using JsonDocument inner = JsonDocument.Parse(outer.RootElement.GetString()!);
                root = inner.RootElement.Clone();
            }
            else
            {
                root = outer.RootElement.Clone();
            }
        }
        catch (JsonException)
        {
            return false;
        }

        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (root.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.Object)
            throw ToException(error);

        result = root;
        return true;
    }

    private static ReconcileException ToException(JsonElement error)
    {
        string code = error.TryGetProperty("code", out JsonElement c) ? c.GetString() ?? "" : "";
        string message = error.TryGetProperty("message", out JsonElement m) ? m.GetString() ?? "" : "";
        return new ReconcileException(code switch
        {
            "stale_ref" => new ToolError(ErrorCode.StaleHandle, message, "ref",
                "Refs last until their element leaves the page. Call browser_read_page or browser_find again."),
            "page_changed" => new ToolError(ErrorCode.BrowserPageChanged, message, "tabId",
                "Call the tool again to work on the page the tab shows now."),
            "sensitive_field" => new ToolError(ErrorCode.ValidationRejected, message, "ref"),
            "invalid_selector" => new ToolError(ErrorCode.ValidationRejected, message, "selector"),
            "no_option" => new ToolError(ErrorCode.ValidationRejected, message, "text",
                "browser_read_page lists the options of a list."),
            "invalid_argument" or "no_element" or "element_disabled" or "unsupported_element"
                => new ToolError(ErrorCode.ValidationRejected, message),
            _ => new ToolError(ErrorCode.BrowserScriptFailed, "The page script failed: " + message)
        });
    }

    private static string LoadLibrary()
    {
        using Stream stream = typeof(BrowserPageScript).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"The embedded resource '{Resource}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
