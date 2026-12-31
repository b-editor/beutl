using System.Runtime.InteropServices;
using Beutl.Media;
using Beutl.Media.Interpolation;

namespace Beutl.Matting.Interpolation;

// What macOS 15.4 and later can do on Apple silicon, in about 35 ms for a frame of 1920 x 1080.
internal sealed partial class AppleFrameInterpolator : ILiveInterpolator
{
    private const string Library = "BeutlAVF";
    private readonly PixelSize _size;
    private nint _handle;

    // The first time for a size, this takes ten seconds and more.
    public AppleFrameInterpolator(PixelSize size)
    {
        _size = size;
        if (Create(size.Width, size.Height, out _handle) is not 0 and var status)
            throw new FrameInterpolationException($"macOS cannot interpolate frames of {size}: {GetError(status)}");
    }

    // A development build on another system has no such library, and an older macOS no such function.
    public static bool IsSupported { get; } = OperatingSystem.IsMacOSVersionAtLeast(15, 4) && HasLibrary() && GetIsSupported() != 0;

    public unsafe Bitmap[] Make(Bitmap before, Bitmap after, ReadOnlySpan<float> times)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        if (before.Width != _size.Width || before.Height != _size.Height)
            throw new ArgumentException("The frames have another size.", nameof(before));

        var made = new Bitmap[times.Length];
        for (int i = 0; i < made.Length; i++)
            made[i] = Bitmap.CreateUninitialized(before.Width, before.Height, before.ColorType, before.AlphaType, before.ColorSpace);
        nint[] outputs = Array.ConvertAll(made, static picture => picture.Data);
        fixed (float* first = times)
        {
            int status = Process(
                _handle, before.Data, after.Data, before.RowBytes, before.ColorType == BitmapColorType.Bgra8888 ? 0 : 1, first, outputs,
                made.Length);
            if (status == 0)
                return made;
            foreach (Bitmap picture in made)
                picture.Dispose();
            throw new FrameInterpolationException($"macOS could not interpolate a frame: {GetError(status)}");
        }
    }

    public void Dispose()
    {
        if (_handle != 0)
            Release(_handle);
        _handle = 0;
    }

    private static bool HasLibrary()
        => NativeLibrary.TryLoad(Library, typeof(AppleFrameInterpolator).Assembly, null, out nint library)
           && NativeLibrary.TryGetExport(library, "beutl_vt_interpolator_create", out _);

    private static string GetError(int status)
    {
        var message = new byte[1024];
        GetLastError(message, message.Length);
        int end = message.AsSpan().IndexOf((byte)0);
        return $"{System.Text.Encoding.UTF8.GetString(message, 0, end < 0 ? message.Length : end)} ({status})";
    }

    [LibraryImport(Library, EntryPoint = "beutl_vt_interpolator_is_supported")]
    private static partial int GetIsSupported();

    [LibraryImport(Library, EntryPoint = "beutl_vt_interpolator_create")]
    private static partial int Create(int width, int height, out nint handle);

    [LibraryImport(Library, EntryPoint = "beutl_vt_interpolator_process")]
    private static unsafe partial int Process(
        nint handle, nint before, nint after, nint bytesPerRow, int format, float* times, [In] nint[] outputs, int count);

    [LibraryImport(Library, EntryPoint = "beutl_vt_interpolator_release")]
    private static partial void Release(nint handle);

    [LibraryImport(Library, EntryPoint = "beutl_avf_last_error_message")]
    private static partial void GetLastError([Out] byte[] message, nint capacity);
}
