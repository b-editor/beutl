using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Platform;
using static Beutl.Editor.Components.WebBrowserTab.LinuxWebKit;

namespace Beutl.Editor.Components.WebBrowserTab;

// WebKitGTK only: WPE hands its picture out in another form.
[SupportedOSPlatform("linux")]
internal static partial class LinuxPageCapture
{
    private const string Cairo = "libcairo.so.2";
    private static readonly Lazy<nint> s_webKit = new(static () => LoadLibrary(GtkLibraries));

    internal static async Task<byte[]> CaptureAsync(IGtkWebViewPlatformHandle handle)
    {
        nint view = handle.WebKitWebView;
        if (view == 0)
            throw new InvalidOperationException("WebKitGTK is not ready.");
        var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnGlibAsync(view, () => Start(view, completion));
        return await completion.Task;
    }

    private static unsafe void Start(nint view, TaskCompletionSource<byte[]> completion)
    {
        var start = (delegate* unmanaged[Cdecl]<nint, int, int, nint, nint, nint, void>)
            NativeLibrary.GetExport(s_webKit.Value, "webkit_web_view_get_snapshot");
        const int visibleRegion = 0,
            noOptions = 0; // WebKitSnapshotRegion, WebKitSnapshotOptions
        start(
            view,
            visibleRegion,
            noOptions,
            0,
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnCaptured,
            GCHandle.ToIntPtr(GCHandle.Alloc(completion))
        );
    }

    // On the GLib thread, and always called once. WebKit keeps the view until then.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnCaptured(nint view, nint result, nint data)
    {
        GCHandle state = GCHandle.FromIntPtr(data);
        var completion = (TaskCompletionSource<byte[]>)state.Target!;
        state.Free();
        nint surface = 0;
        GError* error = null;
        try
        {
            var finish = (delegate* unmanaged[Cdecl]<nint, nint, GError**, nint>)
                NativeLibrary.GetExport(s_webKit.Value, "webkit_web_view_get_snapshot_finish");
            surface = finish(view, result, &error);
            if (surface == 0)
                throw new InvalidOperationException(
                    (error == null ? null : Marshal.PtrToStringUTF8(error->Message)) ?? "WebKitGTK took none."
                );

            using var png = new MemoryStream();
            var stream = GCHandle.Alloc(png);
            try
            {
                int status = WritePng(surface, &OnPngData, GCHandle.ToIntPtr(stream));
                if (status != 0)
                    throw new InvalidOperationException($"Cairo could not encode it ({status}).");
            }
            finally
            {
                stream.Free();
            }
            completion.TrySetResult(png.ToArray());
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
        finally
        {
            if (error != null)
                ErrorFree((nint)error);
            if (surface != 0)
                SurfaceDestroy(surface);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPngData(nint closure, byte* data, uint length)
    {
        const int success = 0,
            writeError = 11; // cairo_status_t
        try
        {
            ((MemoryStream)GCHandle.FromIntPtr(closure).Target!).Write(
                new ReadOnlySpan<byte>(data, checked((int)length))
            );
            return success;
        }
        catch (Exception)
        {
            return writeError;
        }
    }

    [LibraryImport(Cairo, EntryPoint = "cairo_surface_write_to_png_stream")]
    private static unsafe partial int WritePng(
        nint surface,
        delegate* unmanaged[Cdecl]<nint, byte*, uint, int> write,
        nint closure
    );

    [LibraryImport(Cairo, EntryPoint = "cairo_surface_destroy")]
    private static partial void SurfaceDestroy(nint surface);
}
