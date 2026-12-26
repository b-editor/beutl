using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl;

// Escapes only what JSON text needs escaped, for JSON a person or an agent reads as text. The relaxed encoder of
// System.Text.Encodings.Web still writes \uXXXX for an ideographic space, an emoji and any character outside the BMP.
internal sealed unsafe class ReadableJsonEncoder : JavaScriptEncoder
{
    public static readonly ReadableJsonEncoder Instance = new();

    private static readonly JsonWriterOptions s_writerOptions = new() { Encoder = Instance };

    private ReadableJsonEncoder() { }

    // The JSON of a value on one line. Written directly rather than through JsonSerializer, which refuses a value
    // nested more than 64 levels deep.
    public static string Write(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            value.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string Write(JsonNode value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            value.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // A character outside the BMP that has to be escaped is written as two \uXXXX.
    public override int MaxOutputCharactersPerInputCharacter => 12;

    // The quote, the backslash and the controls, and the two separators a reader of the text would take as a line break.
    public override bool WillEncode(int unicodeScalar) =>
        unicodeScalar < 0x20 || unicodeScalar is '"' or '\\' or (>= 0x7F and <= 0x9F) or 0x2028 or 0x2029;

    public override int FindFirstCharacterToEncode(char* text, int textLength)
    {
        for (int i = 0; i < textLength; i++)
        {
            char c = text[i];
            if (char.IsSurrogate(c))
            {
                // A lone surrogate is not text, so the base class replaces it.
                if (!char.IsHighSurrogate(c) || i + 1 >= textLength || !char.IsLowSurrogate(text[i + 1]))
                    return i;
                i++;
            }
            else if (WillEncode(c))
            {
                return i;
            }
        }

        return -1;
    }

    public override bool TryEncodeUnicodeScalar(
        int unicodeScalar,
        char* buffer,
        int bufferLength,
        out int numberOfCharactersWritten
    )
    {
        Span<char> escaped = stackalloc char[12];
        int length = unicodeScalar switch
        {
            '"' => Short(escaped, '"'),
            '\\' => Short(escaped, '\\'),
            '\b' => Short(escaped, 'b'),
            '\f' => Short(escaped, 'f'),
            '\n' => Short(escaped, 'n'),
            '\r' => Short(escaped, 'r'),
            '\t' => Short(escaped, 't'),
            _ => Hex(escaped, unicodeScalar),
        };
        if (length > bufferLength)
        {
            numberOfCharactersWritten = 0;
            return false;
        }

        escaped[..length].CopyTo(new Span<char>(buffer, bufferLength));
        numberOfCharactersWritten = length;
        return true;
    }

    private static int Short(Span<char> destination, char name)
    {
        destination[0] = '\\';
        destination[1] = name;
        return 2;
    }

    private static int Hex(Span<char> destination, int unicodeScalar)
    {
        Span<char> units = stackalloc char[2];
        int count = new Rune(unicodeScalar).EncodeToUtf16(units);
        for (int i = 0; i < count; i++)
        {
            Span<char> unit = destination.Slice(i * 6, 6);
            unit[0] = '\\';
            unit[1] = 'u';
            ((int)units[i]).TryFormat(unit[2..], out _, "X4");
        }

        return count * 6;
    }
}
