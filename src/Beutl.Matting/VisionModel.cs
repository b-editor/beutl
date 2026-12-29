using System.Runtime.InteropServices;
using Beutl.Media.Mattes;
using SkiaSharp;

namespace Beutl.Matting;

// The model of macOS 14 and later, which finds what stands out from the background, people and things alike.
internal sealed partial class VisionModel : IMatteModel
{
    private const string Library = "BeutlAVF";

    // A development build on another system has no such library, and an older macOS no such model.
    public static bool IsSupported { get; } = OperatingSystem.IsMacOSVersionAtLeast(14) && HasLibrary();

    public BackgroundMatte Find(SKBitmap picture)
    {
        const int Side = IMatteModel.Side;
        var values = new byte[Side * Side];
        int status = FindSubjects(picture.GetPixels(), picture.Width, picture.Height, picture.RowBytes, values, Side);
        return status >= 0
            ? new BackgroundMatte(Side, Side, values)
            : throw new BackgroundMatteException($"macOS could not find the subjects of a picture ({status}).");
    }

    public void Dispose()
    {
    }

    private static bool HasLibrary()
    {
        if (!NativeLibrary.TryLoad(Library, typeof(VisionModel).Assembly, null, out nint library))
            return false;
        return NativeLibrary.TryGetExport(library, "beutl_vision_find_subjects", out _);
    }

    // Fills a square with 255 where a subject is, and gives how many there are, or less than 0 where it failed.
    [LibraryImport(Library, EntryPoint = "beutl_vision_find_subjects")]
    private static partial int FindSubjects(nint rgba, int width, int height, nint bytesPerRow, [Out] byte[] matte, int side);
}
