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
    private static readonly Lazy<int> s_libraryLines = new(static () => s_library.Value.Count(c => c == '\n'));

    // How many lines of each script are the library, before what the caller gave.
    internal static int LibraryLines => s_libraryLines.Value;

    // host is the site the call was made for. The script refuses to run on any other.
    internal static string Call(string operation, JsonObject arguments, string? host) =>
        Build(operation, arguments, "null", host);

    // The caller's code becomes source of the call, since a page can forbid eval. As an expression its
    // value is returned; as a function body it returns what the code returns.
    //
    // Code that is source can close the function it is put in and run outside the library, past the library's
    // own check of the site. So the script's first statement is that check: on another site it throws before
    // anything the caller wrote is reached, whatever that text does to the rest of the script. The statement
    // calls nothing and reads only location, which no script can redeclare: a function the caller's text
    // declares is hoisted above it, so a name it called (Error, say) could be the caller's.
    // run names the call: of the scripts that carry the same one, a page runs only the first.
    internal static string Evaluate(string code, bool asExpression, int maxChars, string host, string run) =>
        "if(location.hostname!=="
        + JsonSerializer.Serialize(host)
        + ")throw \"The tab shows another site.\";\n"
        + Build(
            "evaluate",
            new JsonObject
            {
                ["maxChars"] = maxChars,
                ["run"] = run,
                ["again"] = !asExpression,
                ["lines"] = s_libraryLines.Value,
            },
            asExpression ? "async function(){return (\n" + code + "\n);}" : "async function(){\n" + code + "\n}",
            host
        );

    internal static string Library => s_library.Value;

    internal const string EvaluatedCodeHint =
        "Write the script without regular expression literals, the division operator and comments: use new RegExp(\"...\"), "
        + "multiply instead of dividing, and leave comments out. A slash inside a string or a template literal is fine.";

    // Why code cannot be made source of a script, or null when it can.
    //
    // Code that closes the function it is put in reaches the top of the script, where even a function it only
    // declares replaces a global of the page before any check has run. So code is taken only when it provably
    // stays inside: every bracket it closes is one it opened. Counting brackets needs the strings, templates,
    // comments and regular expressions told apart, and whether a slash starts a regular expression depends on
    // the grammar around it. This does not guess: a slash in code is refused, and with it comments and
    // regular expressions, which all begin with one. What is left reads the same way in every engine.
    internal static string? CheckEvaluatedCode(string code)
    {
        const int Template = -1;
        // The bracket depth of each stretch of code, innermost last. A template literal lies between two of
        // them: the code around it, and the code of one of its substitutions.
        var frames = new Stack<int>();
        frames.Push(0);
        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];
            if (frames.Peek() == Template)
            {
                if (c == '\\')
                    i++;
                else if (c == '`')
                    frames.Pop();
                else if (c == '$' && i + 1 < code.Length && code[i + 1] == '{')
                {
                    frames.Push(0);
                    i++;
                }

                continue;
            }

            switch (c)
            {
                case '\'' or '"':
                    int end = i + 1;
                    while (end < code.Length && code[end] != c)
                    {
                        if (code[end] is '\n' or '\r')
                            return "A string literal runs past the end of its line.";
                        end += code[end] == '\\' ? 2 : 1;
                    }

                    if (end >= code.Length)
                        return "A string literal is not closed.";
                    i = end;
                    break;
                case '`':
                    frames.Push(Template);
                    break;
                case '/':
                    return "The script has a slash outside a string: a regular expression literal, a division or a comment.";
                case '<' when string.CompareOrdinal(code, i, "<!--", 0, 4) == 0:
                case '-' when string.CompareOrdinal(code, i, "-->", 0, 3) == 0:
                    return "The script has an HTML comment marker (<!-- or -->).";
                case '(' or '[' or '{':
                    frames.Push(frames.Pop() + 1);
                    break;
                case ')' or ']' or '}':
                    int depth = frames.Pop();
                    if (depth > 0)
                        frames.Push(depth - 1);
                    // The brace that ends a template's substitution leaves the code of that substitution.
                    else if (c != '}' || frames.Count == 0)
                        return "The script closes a bracket it did not open.";
                    break;
            }
        }

        return frames.Count == 1 && frames.Peek() == 0 ? null : "A bracket or a template literal is not closed.";
    }

    // Tells which frame of the tab it runs in: its place in each window around it, from the outside in, then its site and
    // address. It runs in the page's own world, where a frame could pass for another if it had a say in this. So it calls
    // no function, and reads only what no page can replace: window, top, location, and the frames of a window by number.
    internal const string FrameProbe = """
        (function(){
            function search(view, path, depth) {
                for (var i = 0; i < view.length && depth < 12; i++) {
                    var here = path === '' ? '' + i : path + ',' + i;
                    // A page of the same site as this one can have a length of its own making.
                    if (view[i] === void 0) return null;
                    if (view[i] === window) return here;
                    var inner = search(view[i], here, depth + 1);
                    if (inner !== null) return inner;
                }
                return null;
            }
            var place = search(top, '', 0);
            return place === null ? '' : place + '\n' + location.hostname + '\n' + location.href;
        })()
        """;

    internal static (string Path, string Host, string Url)? ReadFrameProbe(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return null;
        // As in TryParse, an engine hands the string back as it is or as a JSON literal.
        if (raw[0] == '"')
        {
            try
            {
                raw = JsonSerializer.Deserialize<string>(raw) ?? "";
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return raw.Split('\n', 3) is [{ Length: > 0 } path, var host, var url] ? (path, host, url) : null;
    }

    private static string Build(string operation, JsonObject arguments, string code, string? host) =>
        "("
        + s_library.Value
        + ")("
        + JsonSerializer.Serialize(operation)
        + ","
        + arguments.ToJsonString()
        + ","
        + code
        + ","
        + (host is null ? "null" : JsonSerializer.Serialize(host))
        + ")";

    // What the script answered, or the tool error it reported.
    internal static JsonElement Parse(string? raw)
    {
        if (!TryParse(raw, out JsonElement result))
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.BrowserScriptFailed,
                    "The page returned no result. It may be loading, or it may not allow scripts.",
                    null,
                    "Call browser_read_page to see what the tab shows, then retry."
                )
            );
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
        return new ReconcileException(
            code switch
            {
                "stale_ref" => new ToolError(
                    ErrorCode.StaleHandle,
                    message,
                    "ref",
                    "Refs last until their element leaves the page. Call browser_read_page or browser_find again."
                ),
                "page_changed" => new ToolError(
                    ErrorCode.BrowserPageChanged,
                    message,
                    "tabId",
                    "Call the tool again to work on the page the tab shows now."
                ),
                "sensitive_field" => new ToolError(ErrorCode.ValidationRejected, message, "ref"),
                "invalid_selector" => new ToolError(ErrorCode.ValidationRejected, message, "selector"),
                "no_option" => new ToolError(
                    ErrorCode.ValidationRejected,
                    message,
                    "text",
                    "browser_read_page lists the options of a list."
                ),
                "invalid_argument" or "no_element" or "element_disabled" or "unsupported_element" => new ToolError(
                    ErrorCode.ValidationRejected,
                    message
                ),
                _ => new ToolError(ErrorCode.BrowserScriptFailed, "The page script failed: " + message),
            }
        );
    }

    private static string LoadLibrary()
    {
        using Stream stream = typeof(BrowserPageScript).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"The embedded resource '{Resource}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
