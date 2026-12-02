using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.Media.Proxy;

internal sealed class ProxyColorSpaceJsonConverter : JsonConverter<BitmapColorSpace>
{
    public ProxyColorSpaceJsonConverter()
    {
    }

    private sealed record ColorSpaceData(BitmapColorSpaceTransferFn Transfer, float[] ToXyzD50);

    public override BitmapColorSpace? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize<ColorSpaceData>(ref reader, options);
        return data is { ToXyzD50.Length: 9 }
            ? BitmapColorSpace.FromTransferAndMatrix(data.Transfer, BitmapColorSpaceXyz.Create(data.ToXyzD50))
            : null;
    }

    public override void Write(Utf8JsonWriter writer, BitmapColorSpace value, JsonSerializerOptions options)
    {
        (BitmapColorSpaceTransferFn transfer, float[] toXyzD50) = value.ToTransferAndMatrix();
        JsonSerializer.Serialize(writer, new ColorSpaceData(transfer, toXyzD50), options);
    }
}
