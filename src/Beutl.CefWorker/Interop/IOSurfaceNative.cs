using System.Runtime.InteropServices;

namespace Beutl.CefWorker.Interop;

/// <summary>The few functions of the IOSurface framework that the worker reads and makes shared textures with.</summary>
internal static unsafe partial class IOSurfaceNative
{
    private const string Library = "/System/Library/Frameworks/IOSurface.framework/IOSurface";

    public const uint LockReadOnly = 1;

    [LibraryImport(Library)]
    public static partial nint IOSurfaceCreate(nint properties);

    [LibraryImport(Library)]
    public static partial uint IOSurfaceGetID(nint buffer);

    [LibraryImport(Library)]
    public static partial nint IOSurfaceLookup(uint id);

    [LibraryImport(Library)]
    public static partial int IOSurfaceLock(nint buffer, uint options, uint* seed);

    [LibraryImport(Library)]
    public static partial int IOSurfaceUnlock(nint buffer, uint options, uint* seed);

    [LibraryImport(Library)]
    public static partial void* IOSurfaceGetBaseAddress(nint buffer);

    [LibraryImport(Library)]
    public static partial nuint IOSurfaceGetWidth(nint buffer);

    [LibraryImport(Library)]
    public static partial nuint IOSurfaceGetHeight(nint buffer);

    [LibraryImport(Library)]
    public static partial nuint IOSurfaceGetBytesPerRow(nint buffer);

    [LibraryImport(Library)]
    public static partial uint IOSurfaceGetPixelFormat(nint buffer);

    /// <summary>The value of one of the framework's exported <c>CFStringRef</c> constants, such as <c>kIOSurfaceWidth</c>.</summary>
    public static nint GetConstant(string name)
    {
        nint library = NativeLibrary.Load(Library);
        return Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));
    }
}
