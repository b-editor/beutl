using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Serialization;

namespace Beutl.Editor.VersionControl.Changes;

// Reads and compares the JSON of project files. Two trees that differ only in formatting, such as key order,
// whitespace or the spelling of a number, are equal.
internal static class PersistedJson
{
    public const string IdKey = "Id";
    public const string TypeKey = "$type";

    private static readonly JsonSerializerOptions s_compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // The tree of a file, or null when it is not JSON.
    public static JsonNode? TryParse(byte[] bytes)
    {
        ReadOnlySpan<byte> json = bytes;
        // Utf8JsonReader rejects a byte order mark, which an editor outside Beutl may add.
        if (json is [0xEF, 0xBB, 0xBF, ..])
        {
            json = json[3..];
        }

        try
        {
            JsonNode? node = JsonNode.Parse(json);
            // An object reads its members on first use, so a malformed one, such as one with a key twice, fails here
            // and not halfway through a comparison.
            Materialize(node);
            return node;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    // A scene or element file as the loader reads it. Files from before preview.9 name the generic types of times over
    // TimeSpan, which the loader reads over MediaTime; newer builds write none, so the renaming applies to any file.
    public static JsonObject? TryParseProjectFile(byte[] bytes)
    {
        if (TryParse(bytes) is not JsonObject root)
        {
            return null;
        }

        CoreSerializer.RenameTimeSpanTypeArguments(root);
        return root;
    }

    public static bool Equal(JsonNode? a, JsonNode? b, bool ignoreIds = false)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        switch (a)
        {
            case JsonObject x when b is JsonObject y:
                return ObjectsEqual(x, y, ignoreIds);
            case JsonArray x when b is JsonArray y:
                if (x.Count != y.Count)
                {
                    return false;
                }

                for (int i = 0; i < x.Count; i++)
                {
                    if (!Equal(x[i], y[i], ignoreIds))
                    {
                        return false;
                    }
                }

                return true;
            case JsonValue x when b is JsonValue y:
                return ValuesEqual(x, y);
            default:
                return false;
        }
    }

    // Two names of one type, such as its name and a former one, are equal. Names that do not resolve, as the names of
    // types from a plugin that is not installed do not, are equal only when spelled alike.
    public static bool TypeNamesEqual(JsonNode? a, JsonNode? b)
    {
        if (
            a is not JsonValue x
            || !x.TryGetValue(out string? first)
            || b is not JsonValue y
            || !y.TryGetValue(out string? second)
        )
        {
            return Equal(a, b);
        }

        if (string.Equals(first, second, StringComparison.Ordinal))
        {
            return true;
        }

        Type? type = TypeFormat.ToType(first);
        return type is not null && type == TypeFormat.ToType(second);
    }

    // The new side's members in its order, then the ones only the old side has.
    public static IEnumerable<string> MemberNames(JsonObject? oldObject, JsonObject? newObject)
    {
        if (newObject is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> member in newObject)
            {
                yield return member.Key;
            }
        }

        if (oldObject is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> member in oldObject)
            {
                if (newObject?.ContainsKey(member.Key) != true)
                {
                    yield return member.Key;
                }
            }
        }
    }

    public static JsonNode? Get(JsonObject? obj, string? key) => obj is null || key is null ? null : obj[key];

    public static bool TryGetId(JsonObject obj, out Guid id)
    {
        id = default;
        return obj.TryGetPropertyValue(IdKey, out JsonNode? node)
            && node is JsonValue value
            && value.TryGetValue(out string? text)
            && Guid.TryParse(text, out id);
    }

    public static string? GetString(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    public static bool GetBoolean(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.GetValueKind() == JsonValueKind.True;

    public static bool IsString(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String;

    public static MediaTime? ReadTime(JsonNode? node) =>
        TryReadValue(node, typeof(MediaTime), out object? value) && value is MediaTime time ? time : null;

    // Reads a value of type, a value type or string, as the property that wrote it reads it. Only such values are
    // read: the serializer options also read objects and file references, which this must not create or open.
    public static bool TryReadValue(JsonNode? node, Type type, out object? value)
    {
        value = null;
        if (node is not JsonValue || (!type.IsValueType && type != typeof(string)))
        {
            return false;
        }

        try
        {
            value = node.Deserialize(type, JsonHelper.SerializerOptions);
            return true;
        }
        catch (Exception)
        {
            // A converter, which a plugin can supply, may throw anything for a value it does not expect.
            return false;
        }
    }

    // The text of a value, without quotes when it is a string.
    public static string ToText(JsonNode node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : ToCompactJson(node);

    public static string ToCompactJson(JsonNode node) => node.ToJsonString(s_compact);

    private static void Materialize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (KeyValuePair<string, JsonNode?> member in obj)
                {
                    Materialize(member.Value);
                }

                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    Materialize(item);
                }

                break;
        }
    }

    private static bool ObjectsEqual(JsonObject a, JsonObject b, bool ignoreIds)
    {
        int count = 0;
        foreach ((string key, JsonNode? value) in a)
        {
            if (ignoreIds && key == IdKey)
            {
                continue;
            }

            if (
                !b.TryGetPropertyValue(key, out JsonNode? other)
                || !(key == TypeKey ? TypeNamesEqual(value, other) : Equal(value, other, ignoreIds))
            )
            {
                return false;
            }

            count++;
        }

        return count == (ignoreIds && b.ContainsKey(IdKey) ? b.Count - 1 : b.Count);
    }

    private static bool ValuesEqual(JsonValue a, JsonValue b)
    {
        JsonValueKind kind = a.GetValueKind();
        if (kind != b.GetValueKind())
        {
            return false;
        }

        return kind switch
        {
            JsonValueKind.Number => NumbersEqual(a.ToJsonString(), b.ToJsonString()),
            JsonValueKind.String => string.Equals(a.GetValue<string>(), b.GetValue<string>(), StringComparison.Ordinal),
            // True, false and null carry nothing besides their kind.
            _ => true,
        };
    }

    // Times are flicks, which a double cannot hold exactly, so a decimal compares them first.
    private static bool NumbersEqual(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return true;
        }

        if (
            decimal.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal x)
            && decimal.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal y)
        )
        {
            return x == y;
        }

        return double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double p)
            && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double q)
            && p.Equals(q);
    }
}

// The items of an array that are objects with an Id, the first of each Id, and the position of each Id among them.
internal readonly record struct IdentityItems(List<(Guid Id, JsonObject Item)> Items, Dictionary<Guid, int> Positions)
{
    public static IdentityItems Of(JsonArray? array)
    {
        var items = new List<(Guid Id, JsonObject Item)>(array?.Count ?? 0);
        var positions = new Dictionary<Guid, int>(array?.Count ?? 0);
        foreach (JsonNode? node in array ?? [])
        {
            if (node is JsonObject obj && PersistedJson.TryGetId(obj, out Guid id) && positions.TryAdd(id, items.Count))
            {
                items.Add((id, obj));
            }
        }

        return new IdentityItems(items, positions);
    }
}
