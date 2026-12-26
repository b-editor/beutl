using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Beutl.Editor.Components.WebBrowserTab;

// Raw WebView2 COM calls shared by the Windows download handler and ad-block backend.
// A slot is the raw vtable index, IUnknown's three methods included.
internal static unsafe class WebView2Vtable
{
    public static nint Method(nint instance, int slot) => (*(nint**)instance)[slot];

    // Calls a getter that hands its result back through an out pointer, throwing on a failed HRESULT.
    public static nint GetObject(nint instance, int slot)
    {
        nint result;
        Marshal.ThrowExceptionForHR(
            ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(instance, slot))(instance, &result)
        );
        return result;
    }

    public static string? GetString(nint instance, int slot)
    {
        nint value = GetObject(instance, slot);
        try
        {
            return Marshal.PtrToStringUni(value);
        }
        finally
        {
            if (value != 0)
                Marshal.FreeCoTaskMem(value);
        }
    }

    // GetString, but null instead of an exception when the getter fails.
    public static string? TryGetString(nint instance, int slot)
    {
        nint value;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(instance, slot))(instance, &value) < 0)
            return null;
        try
        {
            return Marshal.PtrToStringUni(value);
        }
        finally
        {
            Marshal.FreeCoTaskMem(value);
        }
    }

    // Calls a getter that hands a number or a flag back through an out pointer, throwing on a failed HRESULT.
    public static T GetValue<T>(nint instance, int slot)
        where T : unmanaged
    {
        T value;
        Marshal.ThrowExceptionForHR(
            ((delegate* unmanaged[Stdcall]<nint, void*, int>)Method(instance, slot))(instance, &value)
        );
        return value;
    }

    public static int Subscribe<T>(nint instance, int slot, T handler, out long token)
        where T : class
    {
        void* callback = ComInterfaceMarshaller<T>.ConvertToUnmanaged(handler);
        try
        {
            long nativeToken = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, void*, long*, int>)Method(instance, slot))(
                instance,
                callback,
                &nativeToken
            );
            token = nativeToken;
            return hr;
        }
        finally
        {
            ComInterfaceMarshaller<T>.Free(callback);
        }
    }

    public static void Unsubscribe(nint instance, int slot, long token) =>
        _ = ((delegate* unmanaged[Stdcall]<nint, long, int>)Method(instance, slot))(instance, token);

    // ICoreWebView2HttpRequestHeaders::GetHeader; null when the request has no such header.
    public static string? GetHeader(nint headers, string name)
    {
        nint value = 0;
        try
        {
            fixed (char* key = name)
            {
                if (
                    ((delegate* unmanaged[Stdcall]<nint, char*, nint*, int>)Method(headers, 3))(headers, key, &value)
                    < 0
                )
                    return null;
            }
            return Marshal.PtrToStringUni(value);
        }
        finally
        {
            Marshal.FreeCoTaskMem(value);
        }
    }
}
