using System.Text.Json.Nodes;
using Beutl.JsonConverters;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Helpers;

// A patch built from an object is written as an agent reads and writes a document, with times as TimeSpan strings.
// CoreSerializer alone writes the flick counts that files hold, which an agent's document reads as seconds.
internal static class DocumentJson
{
    public static JsonObject Serialize(ICoreSerializable value, CoreSerializerOptions? options = null)
    {
        using (MediaTimeJsonConverter.WriteTimeSpanStrings())
        {
            return CoreSerializer.SerializeToJsonObject(value, options);
        }
    }

    public static JsonNode SerializeNode(object value)
    {
        using (MediaTimeJsonConverter.WriteTimeSpanStrings())
        {
            return CoreSerializer.SerializeToJsonNode(value);
        }
    }
}
