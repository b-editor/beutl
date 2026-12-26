using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Editor.VersionControl.Changes;

// Turns persisted values into the text a change shows, read as the property that saved them reads them.
internal static class ChangeValueFormatter
{
    private const int MaxTextLength = 80;

    public static ProjectChangeValue None => new(Strings.VersionChange_None);

    // valueType is T of the property that saved the value, when it is known.
    public static ProjectChangeValue Format(JsonNode? node, Type? valueType)
    {
        if (node is null)
        {
            return None;
        }

        // An object is named by its type; its members are compared one by one.
        if (
            node is JsonObject obj
            && (obj.ContainsKey(PersistedJson.IdKey) || obj.ContainsKey(PersistedJson.TypeKey))
            && PersistedType.Of(obj, valueType).DisplayName is { Length: > 0 } typeName
        )
        {
            return new ProjectChangeValue(typeName);
        }

        Type? type = valueType is null ? null : Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (
            type is not null
            && PersistedJson.TryReadValue(node, type, out object? value)
            && TryFormat(value) is { } formatted
        )
        {
            return formatted;
        }

        return new ProjectChangeValue(Truncate(PersistedJson.ToText(node)));
    }

    // The old and new values of a change. Two values that differ but show alike, such as two objects of one type
    // compared as values, show their JSON instead.
    public static (ProjectChangeValue Old, ProjectChangeValue New) FormatChange(
        JsonNode? oldNode,
        JsonNode? newNode,
        Type? valueType
    ) => Distinguish(Format(oldNode, valueType), Format(newNode, valueType), oldNode, newNode);

    public static (ProjectChangeValue Old, ProjectChangeValue New) FormatEasingChange(
        JsonNode? oldNode,
        JsonNode? newNode
    ) => Distinguish(FormatEasing(oldNode), FormatEasing(newNode), oldNode, newNode);

    // A key frame saves a parameterless easing as its type's name and a cubic Bézier as its control points
    // (KeyFrame.Serialize).
    public static ProjectChangeValue FormatEasing(JsonNode? easing)
    {
        switch (easing)
        {
            case null:
                return None;
            case JsonObject spline when GetControlPoints(spline) is { } points:
                string separator = CultureInfo.CurrentCulture.TextInfo.ListSeparator + " ";
                return Text($"{Strings.VersionChange_Custom} ({string.Join(separator, points)})");
            case JsonObject:
                return new ProjectChangeValue(Strings.VersionChange_Custom);
            case JsonValue value when value.TryGetValue(out string? name):
                return Text(
                    TypeFormat.ToType(name) is { } type
                        ? TypeDisplayHelpers.GetLocalizedName(type)
                        : PersistedType.SimpleName(name)
                );
            default:
                return Text(PersistedJson.ToText(easing));
        }
    }

    public static ProjectChangeValue Time(MediaTime time) =>
        new(time.ToTimeSpan().ToString("c", CultureInfo.InvariantCulture), Time: time);

    public static ProjectChangeValue Text(string text) => new(Truncate(text));

    public static string Truncate(string text) =>
        text.Length <= MaxTextLength ? text : string.Concat(text.AsSpan(0, MaxTextLength - 1), "…");

    private static ProjectChangeValue? TryFormat(object? value)
    {
        try
        {
            return value switch
            {
                null => None,
                Color color => new ProjectChangeValue(ToHex(color), Color: color),
                MediaTime time => Time(time),
                TimeSpan span => new ProjectChangeValue(
                    span.ToString("c", CultureInfo.InvariantCulture),
                    Time: MediaTime.FromTimeSpan(span)
                ),
                Enum member => new ProjectChangeValue(GetEnumName(member)),
                bool flag => new ProjectChangeValue(flag ? Strings.VersionChange_On : Strings.VersionChange_Off),
                string text => Text(text),
                IFormattable formattable => Text(formattable.ToString(null, CultureInfo.CurrentCulture)),
                _ => null,
            };
        }
        catch (OverflowException)
        {
            // A TimeSpan beyond the range of MediaTime.
            return null;
        }
    }

    private static (ProjectChangeValue Old, ProjectChangeValue New) Distinguish(
        ProjectChangeValue oldValue,
        ProjectChangeValue newValue,
        JsonNode? oldNode,
        JsonNode? newNode
    )
    {
        if (oldValue != newValue || oldNode is null || newNode is null)
        {
            return (oldValue, newValue);
        }

        return TextPair(
            oldNode is JsonValue ? PersistedJson.ToText(oldNode) : PersistedJson.ToCompactJson(oldNode),
            newNode is JsonValue ? PersistedJson.ToText(newNode) : PersistedJson.ToCompactJson(newNode)
        );
    }

    // The old and new texts of a change. Texts that differ only after the cut show from a little before their first
    // difference, so they never read alike.
    public static (ProjectChangeValue Old, ProjectChangeValue New) TextPair(string oldText, string newText)
    {
        if (oldText == newText || Truncate(oldText) != Truncate(newText))
        {
            return (Text(oldText), Text(newText));
        }

        int start = Math.Max(0, oldText.AsSpan().CommonPrefixLength(newText) - 20);
        while (start > 0 && char.IsLowSurrogate(oldText[start]))
        {
            start--;
        }

        return (Text(FromIndex(oldText, start)), Text(FromIndex(newText, start)));
    }

    private static string FromIndex(string text, int start) =>
        start == 0 ? text : string.Concat("…", text.AsSpan(start));

    // X1, Y1, X2 and Y2 in the current culture, or null when the object does not hold all four as numbers.
    private static string[]? GetControlPoints(JsonObject spline)
    {
        string[] points = new string[4];
        string[] names = ["X1", "Y1", "X2", "Y2"];
        for (int i = 0; i < names.Length; i++)
        {
            if (spline[names[i]] is not JsonValue value || !value.TryGetValue(out double point))
            {
                return null;
            }

            points[i] = ((float)point).ToString(CultureInfo.CurrentCulture);
        }

        return points;
    }

    private static string ToHex(Color color) =>
        color.A == byte.MaxValue
            ? $"#{color.R:X2}{color.G:X2}{color.B:X2}"
            : $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";

    private static string GetEnumName(Enum member)
    {
        Type type = member.GetType();
        return Enum.GetName(type, member) is { } name && type.GetField(name) is { } field
            ? TypeDisplayHelpers.GetLocalizedName(field)
            : member.ToString();
    }
}
