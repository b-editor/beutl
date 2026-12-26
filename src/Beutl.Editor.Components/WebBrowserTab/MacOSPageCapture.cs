using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Platform;
using static Beutl.Controls.ObjCRuntime;
using static Beutl.Editor.Components.WebBrowserTab.MacOSBlock;

namespace Beutl.Editor.Components.WebBrowserTab;

[SupportedOSPlatform("macos")]
internal static partial class MacOSPageCapture
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";

    internal static async Task<byte[]> CaptureAsync(IAppleWKWebViewPlatformHandle handle)
    {
        nint image = await SnapshotAsync(handle);
        // Encoding a large page takes long enough to be seen in the editor.
        return await Task.Run(() => EncodePng(image));
    }

    private static unsafe Task<nint> SnapshotAsync(IAppleWKWebViewPlatformHandle handle)
    {
        nint webView = handle.GetWKWebViewRetained();
        if (webView == 0)
            return Task.FromException<nint>(new InvalidOperationException("WKWebView is not ready."));
        var completion = new TaskCompletionSource<nint>(TaskCreationOptions.RunContinuationsAsynchronously);
        nint block = CreateBlock(
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnSnapshot,
            GCHandle.ToIntPtr(GCHandle.Alloc(completion))
        );
        try
        {
            // Without a configuration, the picture is of the visible part, after pending changes are drawn.
            SendVoid(webView, Selector("takeSnapshotWithConfiguration:completionHandler:"), 0, block);
        }
        finally
        {
            BlockRelease(block);
            SendVoid(webView, Selector("release"));
        }

        return completion.Task;
    }

    // Hands over the CGImage, retained.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSnapshot(nint block, nint image, nint error)
    {
        GCHandle state = GCHandle.FromIntPtr(GetState(block));
        var completion = (TaskCompletionSource<nint>)state.Target!;
        state.Free();
        try
        {
            nint picture = image == 0 ? 0 : Send(image, Selector("CGImageForProposedRect:context:hints:"), 0, 0, 0);
            if (picture != 0)
            {
                completion.TrySetResult(Send(picture, Selector("retain")));
                return;
            }

            completion.TrySetException(
                new InvalidOperationException(
                    (error == 0 ? null : ToManagedString(Send(error, Selector("localizedDescription"))))
                        ?? "WKWebView took none."
                )
            );
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private static byte[] EncodePng(nint image)
    {
        nint pool = AutoreleasePoolPush();
        nint bitmap = 0;
        try
        {
            bitmap = Send(Send(GetClass("NSBitmapImageRep"), Selector("alloc")), Selector("initWithCGImage:"), image);
            const nint png = 4; // NSBitmapImageFileTypePNG
            nint data = Send(
                bitmap,
                Selector("representationUsingType:properties:"),
                png,
                Send(GetClass("NSDictionary"), Selector("dictionary"))
            );
            if (data == 0)
                throw new InvalidOperationException("It could not be encoded.");
            byte[] bytes = new byte[checked((int)Send(data, Selector("length")))];
            Marshal.Copy(Send(data, Selector("bytes")), bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            if (bitmap != 0)
                SendVoid(bitmap, Selector("release"));
            SendVoid(image, Selector("release"));
            AutoreleasePoolPop(pool);
        }
    }

    [LibraryImport(LibObjC, EntryPoint = "objc_autoreleasePoolPush")]
    private static partial nint AutoreleasePoolPush();

    [LibraryImport(LibObjC, EntryPoint = "objc_autoreleasePoolPop")]
    private static partial void AutoreleasePoolPop(nint pool);
}
