using System.Runtime.InteropServices;

namespace Beutl.CefWorker.Interop;

// The two structs whose layout CEF declares per operating system. The rest of CefStructs.g.cs is the same everywhere.
// Fields are named as in include/internal/cef_types_{win,mac,linux}.h of the pinned build.

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct cef_main_args_win
{
    public nint instance;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct cef_main_args_posix
{
    public int argc;
    public byte** argv;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct cef_window_info_win
{
    public nuint size;
    public uint ex_style;
    public cef_string_t window_name;
    public uint style;
    public cef_rect_t bounds;
    public nint parent_window;
    public nint menu;
    public int windowless_rendering_enabled;
    public int shared_texture_enabled;
    public int external_begin_frame_enabled;
    public nint window;
    public int runtime_style;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct cef_window_info_mac
{
    public nuint size;
    public cef_string_t window_name;
    public cef_rect_t bounds;
    public int hidden;
    public nint parent_view;
    public int windowless_rendering_enabled;
    public int shared_texture_enabled;
    public int external_begin_frame_enabled;
    public nint view;
    public int runtime_style;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct cef_window_info_linux
{
    public nuint size;
    public cef_string_t window_name;
    public cef_rect_t bounds;
    public nint parent_window;
    public int windowless_rendering_enabled;
    public int shared_texture_enabled;
    public int external_begin_frame_enabled;
    public nint window;
    public int runtime_style;
}

[StructLayout(LayoutKind.Sequential)]
internal struct cef_size_t
{
    public int width;
    public int height;
}

/// <summary>The part of the shared texture's description that is the same on every operating system.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct cef_accelerated_paint_info_common_t
{
    public nuint size;
    public ulong timestamp;
    public cef_size_t coded_size;
    public cef_rect_t visible_rect;
    public cef_rect_t content_rect;
    public cef_size_t source_size;
    public cef_rect_t capture_update_rect;
    public cef_rect_t region_capture_rect;
    public ulong capture_counter;
    public byte has_capture_update_rect;
    public byte has_region_capture_rect;
    public byte has_source_size;
    public byte has_capture_counter;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct cef_accelerated_paint_info_win
{
    public nuint size;
    public nint shared_texture_handle;
    public int format;
    public cef_accelerated_paint_info_common_t extra;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct cef_accelerated_paint_info_mac
{
    public nuint size;
    public nint shared_texture_io_surface;
    public int format;
    public cef_accelerated_paint_info_common_t extra;
}

[StructLayout(LayoutKind.Sequential)]
internal struct cef_accelerated_paint_plane_linux
{
    public uint stride;
    public ulong offset;
    public ulong size;
    public int fd;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct cef_accelerated_paint_info_linux
{
    public nuint size;
    public fixed byte planes[4 * 32];
    public int plane_count;
    public ulong modifier;
    public int format;
    public cef_accelerated_paint_info_common_t extra;
}

/// <summary>The arguments CEF takes for the process it starts in, allocated for the operating system's layout.</summary>
internal static unsafe class PlatformArguments
{
    /// <summary>Allocates the main arguments for <paramref name="args"/>; free with <see cref="NativeMemory.Free"/>.</summary>
    public static void* CreateMainArgs(string[] args)
    {
        if (OperatingSystem.IsWindows())
        {
            var result = (cef_main_args_win*)NativeMemory.AllocZeroed((nuint)sizeof(cef_main_args_win));
            result->instance = GetModuleHandle(null);
            return result;
        }

        // argv[0] is the program, as in a C main; CEF reads the process type and the switches from the rest.
        string[] full = [Environment.ProcessPath ?? "Beutl.CefWorker", .. args];
        var posix = (cef_main_args_posix*)NativeMemory.AllocZeroed((nuint)sizeof(cef_main_args_posix));
        posix->argc = full.Length;
        posix->argv = (byte**)NativeMemory.AllocZeroed((nuint)((full.Length + 1) * sizeof(byte*)));
        for (int i = 0; i < full.Length; i++)
        {
            posix->argv[i] = (byte*)Marshal.StringToCoTaskMemUTF8(full[i]);
        }

        return posix;
    }

    /// <summary>
    /// Allocates the window info of a browser that renders off-screen, with a frame only when asked for. With
    /// <paramref name="sharedTexture"/> the browser hands over its frames as textures of the GPU (<c>OnAcceleratedPaint</c>)
    /// and does not paint them into memory (<c>OnPaint</c>).
    /// </summary>
    public static void* CreateOffscreenWindowInfo(int width, int height, bool sharedTexture = false)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = (cef_window_info_win*)NativeMemory.AllocZeroed((nuint)sizeof(cef_window_info_win));
            info->size = (nuint)sizeof(cef_window_info_win);
            info->bounds = new cef_rect_t { width = width, height = height };
            info->windowless_rendering_enabled = 1;
            info->shared_texture_enabled = sharedTexture ? 1 : 0;
            info->external_begin_frame_enabled = 1;
            return info;
        }

        if (OperatingSystem.IsMacOS())
        {
            var info = (cef_window_info_mac*)NativeMemory.AllocZeroed((nuint)sizeof(cef_window_info_mac));
            info->size = (nuint)sizeof(cef_window_info_mac);
            info->bounds = new cef_rect_t { width = width, height = height };
            info->windowless_rendering_enabled = 1;
            info->shared_texture_enabled = sharedTexture ? 1 : 0;
            info->external_begin_frame_enabled = 1;
            return info;
        }

        var linux = (cef_window_info_linux*)NativeMemory.AllocZeroed((nuint)sizeof(cef_window_info_linux));
        linux->size = (nuint)sizeof(cef_window_info_linux);
        linux->bounds = new cef_rect_t { width = width, height = height };
        linux->windowless_rendering_enabled = 1;
        linux->shared_texture_enabled = sharedTexture ? 1 : 0;
        linux->external_begin_frame_enabled = 1;
        return linux;
    }

    [DllImport("kernel32", EntryPoint = "GetModuleHandleW")]
    private static extern nint GetModuleHandle(string? name);
}
