using System.Runtime.InteropServices;
using Beutl.Html;

namespace Beutl.CefWorker.Interop;

/// <summary>
/// The exports of libcef that the worker calls, resolved once from the library that the downloaded distribution carries.
/// </summary>
/// <remarks>
/// The structs in <c>CefStructs.g.cs</c> were generated from the headers of <see cref="CefPin.Version"/> with
/// <c>CEF_API_VERSION</c> <see cref="CefPin.ApiVersion"/>; <see cref="Load"/> refuses a library whose API hash differs.
/// </remarks>
internal static unsafe class CefLibrary
{
    private static nint s_handle;

    public static delegate* unmanaged[Cdecl]<int, int, byte*> cef_api_hash;
    public static delegate* unmanaged[Cdecl]<int, int> cef_version_info;
    public static delegate* unmanaged[Cdecl]<void*, cef_settings_t*, cef_app_t*, void*, int> cef_initialize;
    public static delegate* unmanaged[Cdecl]<void*, cef_app_t*, void*, int> cef_execute_process;
    public static delegate* unmanaged[Cdecl]<void> cef_shutdown;
    public static delegate* unmanaged[Cdecl]<void> cef_do_message_loop_work;
    public static delegate* unmanaged[Cdecl]<
        void*,
        cef_client_t*,
        cef_string_t*,
        cef_browser_settings_t*,
        void*,
        void*,
        cef_browser_t*> cef_browser_host_create_browser_sync;
    public static delegate* unmanaged[Cdecl]<char*, nuint, cef_string_t*, int, int> cef_string_utf16_set;
    public static delegate* unmanaged[Cdecl]<cef_string_t*, void> cef_string_utf16_clear;
    public static delegate* unmanaged[Cdecl]<cef_string_t*, void> cef_string_userfree_utf16_free;

    public static bool IsLoaded => s_handle != 0;

    /// <summary>The path of the CEF library inside <paramref name="distributionRoot"/>, or null when the layout is not there.</summary>
    public static string? FindLibrary(string distributionRoot)
    {
        string path = CefLayout.LibraryPath(distributionRoot);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Loads libcef and checks it against the API the bindings were generated for.
    /// </summary>
    /// <exception cref="FileNotFoundException">The distribution has no CEF library.</exception>
    /// <exception cref="CefVersionMismatchException">The library is not the one the bindings were generated for.</exception>
    public static void Load(string distributionRoot)
    {
        if (s_handle != 0)
        {
            return;
        }

        string path = FindLibrary(distributionRoot)
            ?? throw new FileNotFoundException("The CEF library is not in the distribution.", distributionRoot);

        if (OperatingSystem.IsLinux())
        {
            // libcef.so links its neighbours (libEGL, libvk_swiftshader, ...) by name.
            string? directory = Path.GetDirectoryName(path);
            if (directory is not null)
            {
                Environment.SetEnvironmentVariable(
                    "LD_LIBRARY_PATH",
                    directory
                        + (
                            Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") is { Length: > 0 } old
                                ? ":" + old
                                : ""
                        )
                );
            }
        }

        nint handle = NativeLibrary.Load(path);
        try
        {
            cef_api_hash = (delegate* unmanaged[Cdecl]<int, int, byte*>)
                NativeLibrary.GetExport(handle, nameof(cef_api_hash));
            cef_version_info = (delegate* unmanaged[Cdecl]<int, int>)
                NativeLibrary.GetExport(handle, nameof(cef_version_info));

            // The first call selects the API version the library serves; it has to come before any other CEF call.
            string actual = Marshal.PtrToStringUTF8((nint)cef_api_hash(CefPin.ApiVersion, 0)) ?? "";
            if (!string.Equals(actual, CefPin.ApiHash, StringComparison.Ordinal))
            {
                throw new CefVersionMismatchException(
                    $"CEF API hash {actual} does not match {CefPin.ApiHash} of {CefPin.Version}."
                );
            }

            cef_initialize = (delegate* unmanaged[Cdecl]<void*, cef_settings_t*, cef_app_t*, void*, int>)
                NativeLibrary.GetExport(handle, nameof(cef_initialize));
            cef_execute_process = (delegate* unmanaged[Cdecl]<void*, cef_app_t*, void*, int>)
                NativeLibrary.GetExport(handle, nameof(cef_execute_process));
            cef_shutdown = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(handle, nameof(cef_shutdown));
            cef_do_message_loop_work = (delegate* unmanaged[Cdecl]<void>)
                NativeLibrary.GetExport(handle, nameof(cef_do_message_loop_work));
            cef_browser_host_create_browser_sync = (delegate* unmanaged[Cdecl]<
                void*,
                cef_client_t*,
                cef_string_t*,
                cef_browser_settings_t*,
                void*,
                void*,
                cef_browser_t*>)
                NativeLibrary.GetExport(handle, nameof(cef_browser_host_create_browser_sync));
            cef_string_utf16_set = (delegate* unmanaged[Cdecl]<char*, nuint, cef_string_t*, int, int>)
                NativeLibrary.GetExport(handle, nameof(cef_string_utf16_set));
            cef_string_utf16_clear = (delegate* unmanaged[Cdecl]<cef_string_t*, void>)
                NativeLibrary.GetExport(handle, nameof(cef_string_utf16_clear));
            cef_string_userfree_utf16_free = (delegate* unmanaged[Cdecl]<cef_string_t*, void>)
                NativeLibrary.GetExport(handle, nameof(cef_string_userfree_utf16_free));
        }
        catch
        {
            NativeLibrary.Free(handle);
            throw;
        }

        s_handle = handle;
    }
}

/// <summary>The loaded library is not the CEF the worker was built against.</summary>
internal sealed class CefVersionMismatchException(string message) : Exception(message);
