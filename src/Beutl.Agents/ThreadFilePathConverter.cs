using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.Agents;

// Reads the path of a file sent with a message. Pictures and texts that Beutl saved for that are in the folder of the threads,
// which moved within the Beutl home after transcripts had named them.
internal sealed class ThreadFilePathConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.GetString() is { } path ? HomeLayout.ResolveFormerPath(path, HomeLayout.AgentThreads) : null;

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        => writer.WriteStringValue(value);
}
