using System.Text;

namespace Beutl.Speech;

// Changes a model file without a library for its format, which is Protocol Buffers.
internal static class OnnxGraphFile
{
    private const int ModelGraph = 7;
    private const int GraphNode = 1;
    private const int NodeOperator = 4;
    private const int NodeAttribute = 5;

    // The attribute accuracy_level = 4: a name, a number, and that it is a number.
    private static readonly byte[] s_level = [0x0a, 14, .. "accuracy_level"u8, 0x18, 4, 0xa0, 0x01, 2];

    // Has the products with 4-bit weights worked out with 8-bit numbers in place of floating point ones, which is several times as fast on a
    // processor and hears the same. The files are published without a word on it, which means floating point.
    public static byte[] WithIntegerProducts(byte[] model)
        => Replace(model, ModelGraph, static graph => Replace(graph, GraphNode, static node => IsProduct(node)
            ? [.. node, (NodeAttribute << 3) | 2, (byte)s_level.Length, .. s_level]
            : node));

    private static bool IsProduct(byte[] node)
    {
        bool isProduct = false;
        Replace(node, NodeOperator, name =>
        {
            isProduct = Encoding.UTF8.GetString(name) == "MatMulNBits";
            return name;
        });
        return isProduct;
    }

    // The same message with other contents in the fields of a number, which hold bytes.
    private static byte[] Replace(byte[] message, int number, Func<byte[], byte[]> change)
    {
        using var output = new MemoryStream(message.Length + 1024);
        int at = 0;
        while (at < message.Length)
        {
            int start = at;
            ulong tag = ReadNumber(message, ref at);
            int length = (tag & 7) switch
            {
                0 => SkipNumber(message, at) - at,
                1 => 8,
                2 => checked((int)ReadNumber(message, ref at)),
                5 => 4,
                _ => throw new InvalidDataException("The model file is damaged."),
            };
            if (length > message.Length - at)
                throw new InvalidDataException("The model file is damaged.");
            if ((tag & 7) == 2 && tag >> 3 == (ulong)number)
            {
                byte[] content = change(message[at..(at + length)]);
                WriteNumber(output, tag);
                WriteNumber(output, (ulong)content.Length);
                output.Write(content);
            }
            else
            {
                output.Write(message, start, at + length - start);
            }

            at += length;
        }

        return output.ToArray();
    }

    private static int SkipNumber(byte[] message, int at)
    {
        ReadNumber(message, ref at);
        return at;
    }

    private static ulong ReadNumber(byte[] message, ref int at)
    {
        ulong value = 0;
        for (int shift = 0; shift < 64 && at < message.Length; shift += 7)
        {
            byte part = message[at++];
            value |= (ulong)(part & 0x7f) << shift;
            if (part < 0x80)
                return value;
        }

        throw new InvalidDataException("The model file is damaged.");
    }

    private static void WriteNumber(MemoryStream output, ulong value)
    {
        for (; value >= 0x80; value >>= 7)
            output.WriteByte((byte)(value | 0x80));
        output.WriteByte((byte)value);
    }
}
