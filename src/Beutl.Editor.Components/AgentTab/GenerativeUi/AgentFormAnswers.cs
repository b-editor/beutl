using System.Text;
using System.Text.Json;
using Beutl.Agents;
using Beutl.Configuration;

namespace Beutl.Editor.Components.AgentTab.GenerativeUi;

// Writes the answers of a form card: the message the agent gets, and each answer as the user reads it.
internal static class AgentFormAnswers
{
    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        // The block is read by the agent and by the user in the thread, not embedded in HTML.
        Encoder = ReadableJsonEncoder.Instance,
    };

    // A line per answered field, then the answers as a JSON block keyed by field id.
    public static string BuildSubmitPrompt(string? title, AgentUiFormNode form, JsonElement values, Rational frameRate)
    {
        var builder = new StringBuilder();
        builder.AppendLine(string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceFormAnswersPrompt, title));
        foreach (AgentUiFormField field in form.Fields)
        {
            if (Format(field, values, frameRate) is { } answer)
                builder.Append("- ").Append(field.Label).Append(": ").AppendLine(answer);
        }
        builder.AppendLine();
        builder.AppendLine("```json");
        builder.AppendLine(JsonSerializer.Serialize(values, s_json));
        builder.Append("```");
        return builder.ToString();
    }

    public static string BuildSkipPrompt(string? title) =>
        string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceFormSkippedPrompt, title);

    // The answer to field in values as the user reads it, or null when the field was not answered. Values read back
    // from a thread may be of an unexpected type; such an answer reads as not answered.
    public static string? Format(AgentUiFormField field, JsonElement values, Rational frameRate)
    {
        if (values.ValueKind != JsonValueKind.Object || !values.TryGetProperty(field.Id, out JsonElement value))
            return null;

        try
        {
            return (field, value.ValueKind) switch
            {
                (AgentUiChoiceField choice, JsonValueKind.String) => OptionLabel(choice, value.GetString()),
                (AgentUiChoiceField choice, JsonValueKind.Array) => Join(
                    value.EnumerateArray().Select(item => OptionLabel(choice, item.GetString()))
                ),
                (AgentUiNumberField number, JsonValueKind.Number) => FormatNumber(number, value.GetDouble()),
                (AgentUiColorField, JsonValueKind.String) => value.GetString(),
                (AgentUiPaletteField, JsonValueKind.Array) => Join(
                    value.EnumerateArray().Select(item => item.GetString())
                ),
                (AgentUiDurationField, JsonValueKind.Number) => FormatDuration(value.GetDouble(), frameRate),
                (AgentUiFontField, JsonValueKind.String) => value.GetString(),
                (AgentUiToggleField, JsonValueKind.True) => AgentStrings.SurfaceFormOn,
                (AgentUiToggleField, JsonValueKind.False) => AgentStrings.SurfaceFormOff,
                (AgentUiTextField, JsonValueKind.String) => value.GetString() is { Length: > 0 } text ? text : null,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException)
        {
            return null;
        }
    }

    public static string FormatNumber(AgentUiNumberField field, double value)
    {
        string text = value.ToString(
            field.Step is { } step ? "F" + GetDecimals(field, step) : "0.###",
            CultureInfo.CurrentCulture
        );
        return field.Unit switch
        {
            null => text,
            "%" or "°" => text + field.Unit,
            _ => text + " " + field.Unit,
        };
    }

    // How many decimals a step needs, such as 1 for 0.5 and 0 for 5.
    // A stepped number lies on the grid that starts at Min, so it needs Min's decimals as well as Step's.
    public static int GetDecimals(AgentUiNumberField field, double step) =>
        Math.Max(GetDecimals(step), GetDecimals(field.Min));

    public static int GetDecimals(double step)
    {
        string text = step.ToString("R", CultureInfo.InvariantCulture);
        if (text.Contains('E', StringComparison.OrdinalIgnoreCase))
            return 6;
        int point = text.IndexOf('.');
        return point < 0 ? 0 : Math.Min(6, text.Length - point - 1);
    }

    public static string FormatDuration(double seconds, Rational frameRate) =>
        TimeDisplayFormatter.Format(MediaTime.FromSeconds(seconds), frameRate, TimeDisplayFormat.Time);

    // Reads a time as the user types it: seconds such as 2.5 or 2.5s, or any time the editor's goto box reads, such as
    // 00:00:02.50, 00:00:02:15 or 75f at frameRate.
    public static bool TryParseDuration(string? text, Rational frameRate, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string trimmed = text.Trim();
        string number = trimmed.EndsWith('s') || trimmed.EndsWith('S') ? trimmed[..^1].TrimEnd() : trimmed;
        if (double.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double plain))
        {
            seconds = plain;
            return double.IsFinite(plain);
        }

        // Relative times count from zero, so +1m is a minute; a negative time, and a marker, which a form has none of, fail.
        if (
            !GotoTimecodeParser.TryParse(
                trimmed,
                frameRate,
                MediaTime.Zero,
                [],
                TimeDisplayFormat.Time,
                out MediaTime time,
                out _
            )
        )
            return false;

        seconds = Math.Round(time.ToSeconds(), 6);
        return true;
    }

    private static string? Join(IEnumerable<string?> items) =>
        items.Where(item => !string.IsNullOrEmpty(item)).ToArray() is { Length: > 0 } parts
            ? string.Join(", ", parts)
            : null;

    private static string? OptionLabel(AgentUiChoiceField field, string? id) =>
        id is null ? null : field.Options.FirstOrDefault(option => option.Id == id)?.Label ?? id;
}
