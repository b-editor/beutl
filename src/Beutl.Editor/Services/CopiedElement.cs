using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Engine;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Services;

// The element that was copied last, in whatever window, whose settings can be pasted on others. A menu has to know what it
// offers when it opens, which is too early to ask the clipboard. Kept as text, so that it holds on to no file, no scene and
// no type of an extension.
internal sealed class CopiedElement
{
    private static readonly ILogger s_logger = Log.CreateLogger<CopiedElement>();
    private string? _json;

    // The kinds of settings that were pasted last, or null for all that there were.
    public IReadOnlyCollection<SettingKind>? LastKinds { get; set; }

    public void Set(string json) => _json = json;

    internal void Clear() => (_json, LastKinds) = (null, null);

    // A new copy each time, which belongs to no scene. Null while nothing was copied.
    public Element? Read() => _json is null ? null : Parse(_json);

    // What the clipboard has when nothing was copied since Beutl started.
    public async Task<Element?> ReadAsync(IClipboardGateway clipboard)
    {
        if (_json is null && (await clipboard.GetFormatsAsync()).Contains(BeutlClipboardFormats.Element)
            && await clipboard.TryGetStringAsync(BeutlClipboardFormats.Element) is { } json && Parse(json) is not null)
        {
            _json ??= json;
        }

        return Read();
    }

    private static Element? Parse(string json)
    {
        if (ClipboardJson.TryParse(json) is not JsonObject obj) return null;

        try
        {
            var element = new Element();
            CoreSerializer.PopulateFromJsonObject(element, obj);
            return element;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or NotSupportedException or IOException)
        {
            s_logger.LogWarning(ex, "The copied element cannot be read.");
            return null;
        }
    }
}
