using System.Buffers;
using System.Text.Json;

namespace Beutl.Services.ProjectSync;

// Replaces texts in JSON and leaves everything else byte by byte as it was, so that a document that is the same on two computers
// is also the same file.
internal static class JsonStrings
{
    // replace gets every text, the names of members too, and gives the text that takes its place, or null when it stays.
    public static byte[] Replace(byte[] json, Func<string, string?> replace)
    {
        var reader = new Utf8JsonReader(json);
        ArrayBufferWriter<byte>? output = null;
        int copied = 0;
        while (reader.Read())
        {
            if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.PropertyName) || replace(reader.GetString()!) is not { } text) continue;

            // Without the quotes.
            int start = (int)reader.TokenStartIndex + 1;
            output ??= new ArrayBufferWriter<byte>(json.Length + 1024);
            output.Write(json.AsSpan(copied, start - copied));
            output.Write(JsonEncodedText.Encode(text, JsonHelper.WriterOptions.Encoder).EncodedUtf8Bytes);
            copied = start + reader.ValueSpan.Length;
        }

        if (output is null) return json;

        output.Write(json.AsSpan(copied));
        return output.WrittenSpan.ToArray();
    }

    // Gives a member of the outermost object another text. Nothing happens when the object has no text under the name.
    public static byte[] ReplaceMember(byte[] json, string name, string text)
    {
        bool isNext = false;
        int depth = 0;
        var reader = new Utf8JsonReader(json);
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject or JsonTokenType.StartArray:
                    depth++;
                    isNext = false;
                    break;
                case JsonTokenType.EndObject or JsonTokenType.EndArray:
                    depth--;
                    break;
                case JsonTokenType.PropertyName:
                    isNext = depth == 1 && reader.ValueTextEquals(name);
                    break;
                case JsonTokenType.String when isNext:
                    int start = (int)reader.TokenStartIndex + 1;
                    return
                    [
                        .. json.AsSpan(0, start),
                        .. JsonEncodedText.Encode(text, JsonHelper.WriterOptions.Encoder).EncodedUtf8Bytes,
                        .. json.AsSpan(start + reader.ValueSpan.Length),
                    ];
                default:
                    isNext = false;
                    break;
            }
        }

        return json;
    }
}
