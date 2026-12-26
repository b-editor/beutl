using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

public static class RemoteJson
{
    // camelCase names, absent instead of null, and strict reading: a missing required member or a null where the
    // type does not allow one is an error rather than a default. The phone's encoders may write "type" anywhere in
    // an object, so the discriminator need not come first.
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            AllowOutOfOrderMetadataProperties = true,
            NumberHandling = JsonNumberHandling.Strict,
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    public static T? FromElement<T>(JsonElement? value) =>
        value is { } element ? element.Deserialize<T>(Options) : default;

    // The element's size in UTF-8 as it is written, without copying it.
    public static int Utf8Length(JsonElement element) =>
        System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(element).Length;
}
