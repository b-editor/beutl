using System.Runtime.InteropServices;

namespace Beutl.Graphics.Backend.Metal;

/// <summary>The IOSurface, Core Foundation and Objective-C calls that open a surface another process drew into as a Metal texture.</summary>
internal static unsafe class IOSurfaceInterop
{
    private const string IOSurface = "/System/Library/Frameworks/IOSurface.framework/IOSurface";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ObjC = "/usr/lib/libobjc.dylib";

    public const uint LockReadOnly = 1;

    // 'BGRA': what CEF draws its frames in.
    public const uint BgraPixelFormat = 0x42475241;

    private const nuint MtlPixelFormatBgra8Unorm = 80;
    private const nuint MtlTextureUsageShaderRead = 1;

    private static readonly IntPtr s_textureDescriptorClass = objc_getClass("MTLTextureDescriptor");
    private static readonly IntPtr s_descriptorSelector = sel_getUid(
        "texture2DDescriptorWithPixelFormat:width:height:mipmapped:"
    );
    private static readonly IntPtr s_setUsage = sel_getUid("setUsage:");
    private static readonly IntPtr s_newTexture = sel_getUid("newTextureWithDescriptor:iosurface:plane:");
    private static readonly IntPtr s_release = sel_getUid("release");
    private static readonly IntPtr s_retainCount = sel_getUid("retainCount");

    [DllImport(IOSurface)]
    public static extern IntPtr IOSurfaceLookup(uint id);

    [DllImport(IOSurface)]
    public static extern int IOSurfaceLock(IntPtr surface, uint options, uint* seed);

    [DllImport(IOSurface)]
    public static extern int IOSurfaceUnlock(IntPtr surface, uint options, uint* seed);

    [DllImport(IOSurface)]
    public static extern void* IOSurfaceGetBaseAddress(IntPtr surface);

    [DllImport(IOSurface)]
    public static extern nuint IOSurfaceGetWidth(IntPtr surface);

    [DllImport(IOSurface)]
    public static extern nuint IOSurfaceGetHeight(IntPtr surface);

    [DllImport(IOSurface)]
    public static extern nuint IOSurfaceGetBytesPerRow(IntPtr surface);

    [DllImport(IOSurface)]
    public static extern uint IOSurfaceGetPixelFormat(IntPtr surface);

    [DllImport(CoreFoundation)]
    public static extern void CFRelease(IntPtr value);

    /// <summary>Opens <paramref name="surface"/> as a texture of <paramref name="device"/>; the caller releases it. Zero when Metal refuses it.</summary>
    public static IntPtr NewTexture(IntPtr device, IntPtr surface, int width, int height)
    {
        IntPtr pool = objc_autoreleasePoolPush();
        try
        {
            IntPtr descriptor = objc_msgSend(
                s_textureDescriptorClass,
                s_descriptorSelector,
                MtlPixelFormatBgra8Unorm,
                (nuint)width,
                (nuint)height,
                0
            );
            if (descriptor == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            objc_msgSend(descriptor, s_setUsage, MtlTextureUsageShaderRead);
            return objc_msgSend(device, s_newTexture, descriptor, surface, 0);
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
    }

    public static void ReleaseObject(IntPtr value)
    {
        if (value != IntPtr.Zero)
        {
            objc_msgSend(value, s_release);
        }
    }

    /// <summary>How many references an Objective-C object has, for tests of who owns what.</summary>
    public static nuint RetainCount(IntPtr value) => (nuint)objc_msgSend(value, s_retainCount);

    [DllImport(ObjC)]
    private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC)]
    private static extern IntPtr sel_getUid([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC)]
    private static extern IntPtr objc_autoreleasePoolPush();

    [DllImport(ObjC)]
    private static extern void objc_autoreleasePoolPop(IntPtr pool);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector, nuint a);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector, IntPtr a, IntPtr b, nuint c);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector, nuint a, nuint b, nuint c, IntPtr d);
}
