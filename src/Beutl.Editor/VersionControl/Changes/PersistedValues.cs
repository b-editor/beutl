using System.Text.Json.Nodes;

namespace Beutl.Editor.VersionControl.Changes;

// A start and the length after it, such as an element's Start and Length or a scene's Start and Duration.
internal readonly record struct PersistedRange(MediaTime Start, MediaTime End, bool StartFromString, bool EndFromString)
{
    public MediaTime Length => End - Start;
}

// Which parts of a range changed.
internal readonly record struct RangeChange(bool Start, bool End, bool Length);

// Whether two saved values read as the same value. Up to preview.9 times were saved as TimeSpan strings, which the
// reader snaps to a frame within two ticks (MediaTimeJsonConverter), so a time read from a string matches the same
// time saved as flicks within two ticks.
internal static class PersistedValues
{
    public static readonly MediaTime StringTimeTolerance = MediaTime.FromTicks(2, MidpointRounding.ToPositiveInfinity);

    // valueType is T of the property that saved the values, when it is known.
    public static bool Match(JsonNode? a, JsonNode? b, Type? valueType)
    {
        if (PersistedJson.Equal(a, b))
        {
            return true;
        }

        Type? type = valueType is null ? null : Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (type == typeof(MediaTime) || type == typeof(TimeSpan))
        {
            return ReadTime(a, type) is { } x
                && ReadTime(b, type) is { } y
                && Within(
                    x,
                    y,
                    PersistedJson.IsString(a) || PersistedJson.IsString(b) ? StringTimeTolerance : MediaTime.Zero
                );
        }

        return type is not null
            && PersistedJson.TryReadValue(a, type, out object? first)
            && PersistedJson.TryReadValue(b, type, out object? second)
            && Equals(first, second);
    }

    public static bool TimesMatch(JsonNode? a, JsonNode? b) => Match(a, b, typeof(MediaTime));

    // The length is judged by the end it reaches: MediaTimeJsonConverter.LengthRead reads a length saved as a string
    // from the end that the start and length strings add up to.
    public static PersistedRange ReadRange(JsonObject obj, string startKey, string lengthKey)
    {
        JsonNode? startNode = obj[startKey];
        JsonNode? lengthNode = obj[lengthKey];
        MediaTime start = PersistedJson.ReadTime(startNode) ?? MediaTime.Zero;
        bool startFromString = PersistedJson.IsString(startNode);
        bool lengthFromString = PersistedJson.IsString(lengthNode);
        MediaTime end =
            startFromString
            && lengthFromString
            && TryReadTicks(startNode, out long startTicks)
            && TryReadTicks(lengthNode, out long lengthTicks)
                ? MediaTime.FromTicks(startTicks + lengthTicks, MidpointRounding.ToPositiveInfinity)
                : start + (PersistedJson.ReadTime(lengthNode) ?? MediaTime.Zero);
        return new PersistedRange(start, end, startFromString, startFromString || lengthFromString);
    }

    // A length read from strings carries the error of its start and of its end.
    public static RangeChange Compare(PersistedRange oldRange, PersistedRange newRange)
    {
        MediaTime startTolerance =
            oldRange.StartFromString || newRange.StartFromString ? StringTimeTolerance : MediaTime.Zero;
        MediaTime endTolerance =
            oldRange.EndFromString || newRange.EndFromString ? StringTimeTolerance : MediaTime.Zero;
        return new RangeChange(
            !Within(oldRange.Start, newRange.Start, startTolerance),
            !Within(oldRange.End, newRange.End, endTolerance),
            !Within(oldRange.Length, newRange.Length, startTolerance + endTolerance)
        );
    }

    private static bool Within(MediaTime a, MediaTime b, MediaTime tolerance) =>
        Int128.Abs((Int128)a.Flicks - b.Flicks) <= tolerance.Flicks;

    private static MediaTime? ReadTime(JsonNode? node, Type type)
    {
        if (type == typeof(MediaTime))
        {
            return PersistedJson.ReadTime(node);
        }

        try
        {
            return PersistedJson.TryReadValue(node, typeof(TimeSpan), out object? value) && value is TimeSpan span
                ? MediaTime.FromTimeSpan(span)
                : null;
        }
        catch (OverflowException)
        {
            // A TimeSpan beyond the range of MediaTime.
            return null;
        }
    }

    private static bool TryReadTicks(JsonNode? node, out long ticks)
    {
        ticks =
            PersistedJson.TryReadValue(node, typeof(TimeSpan), out object? value) && value is TimeSpan span
                ? span.Ticks
                : 0;
        return value is TimeSpan;
    }
}
