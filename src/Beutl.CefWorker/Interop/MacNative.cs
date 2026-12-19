using System.Runtime.InteropServices;

namespace Beutl.CefWorker.Interop;

/// <summary>The Objective-C runtime, Core Foundation and Metal calls that the macOS shared textures are made with.</summary>
internal static unsafe class MacNative
{
    private const string ObjC = "/usr/lib/libobjc.dylib";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Metal = "/System/Library/Frameworks/Metal.framework/Metal";

    // ---- Objective-C ----

    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    public static extern nint GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    public static extern nint Selector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector, nint a);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector, nuint a);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector, nint a, nint b);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector, nint a, nint b, nuint c);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector, nuint a, nuint b, nuint c, nint d);

    [DllImport(ObjC)]
    public static extern nint objc_autoreleasePoolPush();

    [DllImport(ObjC)]
    public static extern void objc_autoreleasePoolPop(nint pool);

    // ---- Core Foundation ----

    [DllImport(CoreFoundation)]
    public static extern nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keyCallBacks, nint valueCallBacks);

    [DllImport(CoreFoundation)]
    public static extern void CFDictionarySetValue(nint dictionary, nint key, nint value);

    [DllImport(CoreFoundation)]
    public static extern nint CFNumberCreate(nint allocator, int type, int* value);

    [DllImport(CoreFoundation)]
    public static extern void CFRelease(nint value);

    [DllImport(CoreFoundation)]
    public static extern nint CFRetain(nint value);

    /// <summary>The address of a data symbol of Core Foundation, such as the callbacks of a dictionary of CF types.</summary>
    public static nint CoreFoundationSymbol(string name) => NativeLibrary.GetExport(NativeLibrary.Load(CoreFoundation), name);

    /// <summary>The value of one of Core Foundation's exported constants, such as <c>kCFBooleanTrue</c>.</summary>
    public static nint CoreFoundationConstant(string name) => Marshal.ReadIntPtr(CoreFoundationSymbol(name));

    // ---- Metal ----

    [DllImport(Metal)]
    public static extern nint MTLCreateSystemDefaultDevice();
}
