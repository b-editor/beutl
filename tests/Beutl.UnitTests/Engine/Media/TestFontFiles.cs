using System.Buffers.Binary;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Media;

// The test assembly's fonts as files. Copies of one font are told apart by the fontRevision their head table carries.
internal static class TestFontFiles
{
    private const uint HeadTag = 0x68656164;

    public static FontFamily Variable { get; } = new("Beutl Test Variable");

    public static FontFamily Roboto { get; } = new("Roboto");

    public static Stream Open(string name) =>
        typeof(TestFontFiles).Assembly.GetManifestResourceStream("Beutl.UnitTests.Assets.Font." + name)!;

    public static byte[] Read(string name)
    {
        using Stream input = Open(name);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    // Writes the variable font with the revision, making its folder first.
    public static string WriteVariable(string path, uint revision)
    {
        byte[] font = Read("BeutlTestVariable.ttf");
        BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(HeadOffset(font) + 4), revision);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, font);
        return path;
    }

    // The revision of the variable font a manager resolves.
    public static uint VariableRevision(FontManager fonts) => Revision(fonts.ResolveSkia(new Typeface(Variable)));

    public static uint Revision(SKTypeface face) =>
        BinaryPrimitives.ReadUInt32BigEndian(face.GetTableData(HeadTag).AsSpan(4));

    // A manager that reads the folders, as the installed fonts.
    public static FontManager CreateManager(params IEnumerable<string> folders)
    {
        var configuration = new Beutl.Configuration.FontConfig();
        configuration.FontDirectories.Clear();
        foreach (string folder in folders)
            configuration.FontDirectories.Add(folder);
        return new FontManager(configuration);
    }

    private static int HeadOffset(byte[] font)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        for (int index = 0; index < count; index++)
        {
            int entry = 12 + index * 16;
            if (BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(entry)) == HeadTag)
                return (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(entry + 8));
        }

        throw new InvalidDataException("Font has no head table.");
    }
}
