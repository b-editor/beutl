using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Beutl.Api.Services.KeyProtection;

// The CoreFoundation objects of a call to macOS's Security framework. Disposing it releases them.
[SupportedOSPlatform("macos")]
[ExcludeFromCodeCoverage(Justification = "macOS interop runs only on macOS; CI collects coverage on Linux.")]
internal sealed partial class CFObjects : IDisposable
{
    public const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private const nint NumberIntType = 9;

    private readonly List<nint> _objects = [];

    public static nint True => Marshal.ReadIntPtr(Symbol(CoreFoundation, "kCFBooleanTrue"));

    public static nint False => Marshal.ReadIntPtr(Symbol(CoreFoundation, "kCFBooleanFalse"));

    // A constant of the Security framework.
    public static nint Constant(string name) => Marshal.ReadIntPtr(Symbol(Security, name));

    // Takes over an object that the caller owns.
    public nint Add(nint value)
    {
        if (value == 0)
            throw new CryptographicException("macOS did not return an object.");

        _objects.Add(value);
        return value;
    }

    public nint CreateString(string value) => Add(CFStringCreateWithCharacters(0, value, value.Length));

    public nint CreateNumber(int value) => Add(CFNumberCreate(0, NumberIntType, in value));

    public nint CreateData(byte[] value) => Add(CFDataCreate(0, value, value.Length));

    // The keys are names of constants of the Security framework.
    public nint CreateDictionary(params ReadOnlySpan<(string Key, nint Value)> entries)
    {
        nint dictionary = Add(
            CFDictionaryCreateMutable(
                0,
                0,
                Symbol(CoreFoundation, "kCFTypeDictionaryKeyCallBacks"),
                Symbol(CoreFoundation, "kCFTypeDictionaryValueCallBacks")
            )
        );
        foreach ((string key, nint value) in entries)
        {
            CFDictionarySetValue(dictionary, Constant(key), value);
        }

        return dictionary;
    }

    public static nint GetValue(nint dictionary, string key)
    {
        nint value = CFDictionaryGetValue(dictionary, Constant(key));
        return value != 0 ? value : throw new CryptographicException($"macOS did not return {key}.");
    }

    public static nint[] GetItems(nint array)
    {
        nint[] items = new nint[CFArrayGetCount(array)];
        for (int i = 0; i < items.Length; i++)
        {
            items[i] = CFArrayGetValueAtIndex(array, i);
        }

        return items;
    }

    // The code of a CFError, which the caller still owns.
    public static nint GetErrorCode(nint error) => CFErrorGetCode(error);

    public static byte[] ToArray(nint data)
    {
        byte[] result = new byte[CFDataGetLength(data)];
        Marshal.Copy(CFDataGetBytePtr(data), result, 0, result.Length);
        return result;
    }

    public void Dispose()
    {
        foreach (nint value in _objects)
        {
            CFRelease(value);
        }

        _objects.Clear();
    }

    private static nint Symbol(string library, string name) =>
        NativeLibrary.GetExport(NativeLibrary.Load(library), name);

    [LibraryImport(CoreFoundation, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CFStringCreateWithCharacters(nint allocator, string characters, nint length);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFNumberCreate(nint allocator, nint type, in int value);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDataCreate(nint allocator, byte[] bytes, nint length);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDataGetLength(nint data);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDataGetBytePtr(nint data);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDictionaryCreateMutable(
        nint allocator,
        nint capacity,
        nint keyCallBacks,
        nint valueCallBacks
    );

    [LibraryImport(CoreFoundation)]
    private static partial void CFDictionarySetValue(nint dictionary, nint key, nint value);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDictionaryGetValue(nint dictionary, nint key);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFArrayGetCount(nint array);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFArrayGetValueAtIndex(nint array, nint index);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFErrorGetCode(nint error);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(nint value);
}
