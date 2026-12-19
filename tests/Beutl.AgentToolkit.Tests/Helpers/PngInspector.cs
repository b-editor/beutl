using System.Buffers.Binary;
using System.Text;

namespace Beutl.AgentToolkit.Tests.Helpers;

internal static class PngInspector
{
    // The zlib header's two FLEVEL bits: 0 for compression level 0 or 1, 2 for the default level 6.
    public const int FastestZlibLevelFlag = 0;
    public const int DefaultZlibLevelFlag = 2;

    // The FLEVEL bits of the zlib header that starts the first IDAT chunk of a PNG.
    public static int ZlibLevelFlag(string pngPath) => ZlibLevelFlag(File.ReadAllBytes(pngPath));

    public static int ZlibLevelFlag(byte[] png)
    {
        int position = 8;
        while (position + 8 <= png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position));
            if (Encoding.ASCII.GetString(png, position + 4, 4) == "IDAT")
            {
                return png[position + 8 + 1] >> 6;
            }

            position += 12 + length;
        }

        throw new InvalidDataException("The PNG has no IDAT chunk.");
    }
}
