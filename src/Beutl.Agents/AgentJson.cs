using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.Agents;

internal static class AgentJson
{
    // Messages between the app and its worker, which ship together, so a name the other side does not know is an error.
    internal static readonly JsonSerializerOptions Options = Create(
        new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    );

    // The thread index, transcripts, drafts and cards on disk, which a newer build may have written.
    internal static readonly JsonSerializerOptions StoredOptions = Create(new LenientEnumConverterFactory());

    internal static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    internal static T Read<T>(JsonElement? value) =>
        value is { } element && element.Deserialize<T>(Options) is { } result
            ? result
            : throw new JsonException($"Expected {typeof(T).Name}.");

    private static JsonSerializerOptions Create(JsonConverter enums) =>
        new(JsonSerializerDefaults.Web)
        {
            AllowOutOfOrderMetadataProperties = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { enums },
        };

    // Writes enum names in camel case, and reads a name this build does not know, as a newer build may write, as the
    // enum's default rather than failing the whole line, index or draft.
    private sealed class LenientEnumConverterFactory : JsonConverterFactory
    {
        private readonly JsonStringEnumConverter _names = new(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)
                Activator.CreateInstance(
                    typeof(LenientEnumConverter<>).MakeGenericType(typeToConvert),
                    _names.CreateConverter(typeToConvert, options)
                )!;
    }

    private sealed class LenientEnumConverter<T>(JsonConverter names) : JsonConverter<T>
        where T : struct, Enum
    {
        private readonly JsonConverter<T> _names = (JsonConverter<T>)names;

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
                return _names.Read(ref reader, typeToConvert, options);
            try
            {
                return _names.Read(ref reader, typeToConvert, options);
            }
            catch (JsonException)
            {
                return default;
            }
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            _names.Write(writer, value, options);

        public override T ReadAsPropertyName(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options
        ) => _names.ReadAsPropertyName(ref reader, typeToConvert, options);

        public override void WriteAsPropertyName(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            _names.WriteAsPropertyName(writer, value, options);
    }
}
