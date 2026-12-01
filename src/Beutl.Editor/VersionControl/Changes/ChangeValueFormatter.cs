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
        if (node is JsonObject obj && (obj.ContainsKey(PersistedJson.IdKey) || obj.ContainsKey(PersistedJson.TypeKey))
            && PersistedType.Of(obj, valueType).DisplayName is { Length: > 0 } typeName)
        {
            return new ProjectChangeValue(typeName);
        }

        Type? type = valueType is null ? null : Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (type is not null && PersistedJson.TryReadValue(node, type, out object? value)
            && TryFormat(value) is { } formatted)
        {
            return formatted;
        }

        return new ProjectChangeValue(Truncate(PersistedJson.ToText(node)));
    }

    public static ProjectChangeValue Time(MediaTime time)
        => new(time.ToTimeSpan().ToString("c", CultureInfo.InvariantCulture), Time: time);

    public static ProjectChangeValue Text(string text) => new(Truncate(text));

    public static string Truncate(string text)
        => text.Length <= MaxTextLength ? text : string.Concat(text.AsSpan(0, MaxTextLength - 1), "…");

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
                    span.ToString("c", CultureInfo.InvariantCulture), Time: MediaTime.FromTimeSpan(span)),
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

    private static string ToHex(Color color)
        => color.A == byte.MaxValue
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
