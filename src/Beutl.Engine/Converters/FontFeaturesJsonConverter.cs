using System.Text.Json;
using System.Text.Json.Serialization;
using Beutl.Media;

namespace Beutl.Converters;

// { "tnum": 1, "liga": 0 }
internal sealed class FontFeaturesJsonConverter : JsonConverter<FontFeatures>
{
    public override FontFeatures Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("FontFeatures is an object of feature tags and numbers, such as { \"tnum\": 1 }.");

        var items = new List<FontFeature>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string tag = reader.GetString()!;
            reader.Read();
            int value = reader.TokenType switch
            {
                JsonTokenType.True => 1,
                JsonTokenType.False => 0,
                JsonTokenType.Number when reader.TryGetInt32(out int number) => number,
                _ => throw new JsonException($"The font feature '{tag}' takes a whole number."),
            };
            items.Add(new FontFeature(tag, value));
        }

        try
        {
            return new FontFeatures(items);
        }
        catch (ArgumentException ex)
        {
            throw new JsonException(ex.Message, ex);
        }
    }

    public override void Write(Utf8JsonWriter writer, FontFeatures value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (FontFeature item in value.Items)
            writer.WriteNumber(item.Tag, item.Value);
        writer.WriteEndObject();
    }
}
