using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Refit;

namespace Beutl.Api.Services.SettingsSync;

// JSON as settings sync compares and sends it.
//
// The server parses each document and writes it again with JavaScript's JSON, so a number is a double there: a value that
// can exceed 2^53, such as a 64-bit id, has to go into a document as a string. No synced setting needs that today.
internal static class SettingsSyncJson
{
    // The server takes at most this much content, as compact UTF-8 JSON.
    public const int MaxContentBytes = 256 * 1024;

    // A version is cut to what the server takes.
    public const int MaxClientVersionLength = 64;

    // Refit's options for the settings sync client, with non-ASCII text written as it is rather than as \uXXXX, which
    // would count six bytes per character against the size limit.
    public static JsonSerializerOptions WireOptions { get; } = CreateWireOptions();

    // As the server measures content: compact UTF-8 JSON.
    public static int ContentBytes(JsonObject content) => JsonSerializer.SerializeToUtf8Bytes(content, WireOptions).Length;

    private static JsonSerializerOptions CreateWireOptions()
    {
        JsonSerializerOptions options = SystemTextJsonContentSerializer.GetDefaultJsonSerializerOptions();
        options.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        options.WriteIndented = false;
        return options;
    }

    // Equal as values: numbers by value and objects whatever their key order. The server parses each document and writes
    // it again, so 1.0 comes back as 1; comparing text would take that for a change and push it back.
    public static bool DeepEquals(JsonNode? left, JsonNode? right)
    {
        switch (left, right)
        {
            case (null, null):
                return true;
            case (JsonObject a, JsonObject b):
                if (a.Count != b.Count)
                    return false;

                foreach ((string key, JsonNode? value) in a)
                {
                    if (!b.TryGetPropertyValue(key, out JsonNode? other) || !DeepEquals(value, other))
                        return false;
                }

                return true;
            case (JsonArray a, JsonArray b):
                if (a.Count != b.Count)
                    return false;

                for (int i = 0; i < a.Count; i++)
                {
                    if (!DeepEquals(a[i], b[i]))
                        return false;
                }

                return true;
            case (JsonValue a, JsonValue b) when a.GetValueKind() == JsonValueKind.Number
                                                && b.GetValueKind() == JsonValueKind.Number:
                return NumbersEqual(a.ToJsonString(), b.ToJsonString());
            case (JsonValue a, JsonValue b):
                return JsonNode.DeepEquals(a, b);
            default:
                return false;
        }
    }

    private static bool NumbersEqual(string left, string right)
    {
        if (decimal.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal a)
            && decimal.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal b))
        {
            return a == b;
        }

        return double.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
               && double.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
               && x.Equals(y);
    }
}
