using System.Collections.Frozen;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media.Encoding;

namespace Beutl.AgentToolkit.Rendering;

/// <summary>A setting of an encoder with its value. Choices has the names of the values where there are only a few.</summary>
public sealed record EncoderSetting(string Name, JsonNode? Value, IReadOnlyList<string>? Choices);

// The settings of any encoder by their names, which is how those of extensions are read and set.
internal static class EncoderSettingValues
{
    // Parameters of their own set these, and the last ones are no settings.
    private static readonly FrozenDictionary<string, string?> s_others = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(VideoEncoderSettings.DestinationSize)] = "width and height",
        [nameof(VideoEncoderSettings.FrameRate)] = "frameRateNumerator and frameRateDenominator",
        [nameof(AudioEncoderSettings.SampleRate)] = "sampleRate",
        [nameof(VideoEncoderSettings.SourceSize)] = null,
        ["CodecOptions"] = null,
        [nameof(CoreObject.Id)] = null,
        [nameof(CoreObject.Name)] = null,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<EncoderSetting> List(MediaEncoderSettings settings)
    {
        JsonObject? json = EncoderSettingsJson.Serialize(settings);
        return
        [
            .. Find(settings).Select(property => property.ValueType.IsEnum
                ? new EncoderSetting(property.Name, property.Value?.ToString(), [.. Enum.GetNames(property.ValueType)])
                : new EncoderSetting(property.Name, json?[property.Name]?.DeepClone(), null)),
        ];
    }

    // parameter is that of the tool that values come from. A setting that is not there, or cannot have its value, is refused.
    public static void Apply(MediaEncoderSettings settings, JsonObject values, string parameter)
    {
        var others = new JsonObject();
        foreach ((string name, JsonNode? value) in values)
        {
            if (Find(settings).FirstOrDefault(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } property)
                throw Refuse(settings, name, parameter);

            if (property.ValueType.IsEnum && value is JsonValue text && text.TryGetValue(out string? choice))
            {
                if (!Enum.TryParse(property.ValueType, choice, ignoreCase: true, out object? parsed))
                {
                    throw ReconcileException.Rejected(
                        $"{property.Name} cannot be '{choice}'. Choose one of: {string.Join(", ", Enum.GetNames(property.ValueType))}.", parameter);
                }

                property.Value = parsed;
            }
            else
            {
                others[property.Name] = value?.DeepClone();
            }
        }

        if (others.Count == 0) return;

        try
        {
            EncoderSettingsJson.Populate(settings, others);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw ReconcileException.Rejected($"These values cannot be used for {string.Join(", ", others.Select(pair => pair.Key))}: {ex.GetBaseException().Message}", parameter);
        }
    }

    private static IEnumerable<IProperty> Find(MediaEncoderSettings settings) => settings.Properties.Where(property => !s_others.ContainsKey(property.Name));

    private static ReconcileException Refuse(MediaEncoderSettings settings, string name, string parameter)
        => s_others.TryGetValue(name, out string? other) && other is not null
            ? ReconcileException.Rejected($"Set {name} with {other}.", parameter)
            : ReconcileException.Rejected(
                $"This encoder has no setting '{name}'. It has: {string.Join(", ", Find(settings).Select(property => property.Name))}.", parameter);
}
