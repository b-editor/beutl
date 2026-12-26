using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl.JsonConverters;

// A time as an agent writes it: a number of seconds, as a JSON number or as a text that holds one ("8", "0.5"), or a
// TimeSpan string ("00:00:08"). TimeSpan reads a text of digits alone as days and a JSON number reads as a count of flicks,
// neither of which an agent means, so every place that reads a time an agent wrote reads it here.
internal static class AgentTime
{
    // The forms an agent may write, as an error or a description tells it.
    internal const string Forms =
        "a number of seconds such as 8 or 0.5, or a TimeSpan string such as \"00:00:08\" or \"00:00:01.500\" "
        + "(\"0:08\" is hours and minutes, so 8 minutes)";

    // A text that holds a number, as a JSON number is written, and in the invariant culture whichever culture reads. NaN and
    // the infinities are numbers to the parser; TryFromSeconds refuses them.
    internal static bool TryParseSeconds(string? text, out double seconds)
    {
        seconds = 0;
        return text is not null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);
    }

    // Seconds as the TimeSpan that "00:00:00.57" is for 0.57: the nearest tick, where a cast would take the tick below when
    // the product falls just short of it. A time past what a TimeSpan reaches is none, as are NaN and the infinities.
    internal static bool TryFromSeconds(double seconds, out TimeSpan value)
    {
        if (
            !double.IsFinite(seconds)
            || seconds < TimeSpan.MinValue.TotalSeconds
            || seconds > TimeSpan.MaxValue.TotalSeconds
        )
        {
            value = default;
            return false;
        }

        double ticks = Math.Round(seconds * TimeSpan.TicksPerSecond, MidpointRounding.AwayFromZero);
        value =
            ticks >= long.MaxValue ? TimeSpan.MaxValue
            : ticks <= long.MinValue ? TimeSpan.MinValue
            : TimeSpan.FromTicks((long)ticks);
        return true;
    }

    // The time a text holds: seconds if it is a number, otherwise a TimeSpan string, whose hours and minutes read as
    // TimeSpan reads them ("0:08" is 8 minutes). Any other text is not a time.
    internal static bool TryParse(string? text, out TimeSpan value)
    {
        if (TryParseSeconds(text, out double seconds))
        {
            return TryFromSeconds(seconds, out value);
        }

        value = default;
        return text is not null && TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out value);
    }

    // The time a JSON number or text holds.
    internal static bool TryRead(JsonNode? node, out TimeSpan value)
    {
        if (node is JsonValue json)
        {
            if (TryReadSeconds(json, out double seconds))
            {
                return TryFromSeconds(seconds, out value);
            }

            if (json.TryGetValue(out TimeSpan span))
            {
                value = span;
                return true;
            }

            value = default;
            return json.TryGetValue(out string? text) && TryParse(text, out value);
        }

        value = default;
        return false;
    }

    // The seconds a JSON number holds, or a text that holds a number; whether they make a time is for TryFromSeconds.
    internal static bool TryReadSeconds(JsonNode? node, out double seconds)
    {
        seconds = 0;
        if (node is not JsonValue json)
        {
            return false;
        }

        // A JsonValue keeps the CLR type it was created from, so a literal 0 does not answer TryGetValue<double>; each
        // numeric type is asked for in turn.
        if (json.TryGetValue(out double asDouble))
        {
            seconds = asDouble;
            return true;
        }

        if (json.TryGetValue(out float asFloat))
        {
            seconds = asFloat;
            return true;
        }

        if (json.TryGetValue(out decimal asDecimal))
        {
            seconds = (double)asDecimal;
            return true;
        }

        if (json.TryGetValue(out long asLong))
        {
            seconds = asLong;
            return true;
        }

        if (json.TryGetValue(out int asInt))
        {
            seconds = asInt;
            return true;
        }

        if (json.TryGetValue(out JsonElement element) && element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetDouble(out seconds);
        }

        return json.TryGetValue(out string? text) && TryParseSeconds(text, out seconds);
    }
}
