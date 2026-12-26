using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text.Json;
using Avalonia.Platform;
using static Beutl.Editor.Components.WebBrowserTab.WebView2Vtable;

namespace Beutl.Editor.Components.WebBrowserTab;

internal static partial class WindowsPageCapture
{
    internal static unsafe Task<byte[]> CaptureAsync(IWindowsWebView2PlatformHandle handle)
    {
        // The adapter lends this reference for the synchronous call.
        nint webView = handle.CoreWebView2;
        if (webView == 0)
            return Task.FromException<byte[]>(new InvalidOperationException("WebView2 is not ready."));
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void* completed = ComInterfaceMarshaller<IDevToolsMethodCompletedHandler>.ConvertToUnmanaged(
            new CapturedHandler(completion)
        );
        try
        {
            fixed (char* method = "Page.captureScreenshot")
            fixed (char* json = """{"format":"png","optimizeForSpeed":true}""")
            {
                // ICoreWebView2::CallDevToolsProtocolMethod
                Marshal.ThrowExceptionForHR(
                    ((delegate* unmanaged[Stdcall]<nint, char*, char*, void*, int>)Method(webView, 36))(
                        webView,
                        method,
                        json,
                        completed
                    )
                );
            }
        }
        catch (Exception ex)
        {
            return Task.FromException<byte[]>(ex);
        }
        finally
        {
            ComInterfaceMarshaller<IDevToolsMethodCompletedHandler>.Free(completed);
        }

        return DecodeAsync(completion.Task);
    }

    private static Task<byte[]> DecodeAsync(Task<string> captured) =>
        Task.Run(async () =>
        {
            using var document = JsonDocument.Parse(await captured.ConfigureAwait(false));
            return document.RootElement.GetProperty("data").GetBytesFromBase64();
        });

    [GeneratedComClass]
    private sealed partial class CapturedHandler(TaskCompletionSource<string> completion)
        : IDevToolsMethodCompletedHandler
    {
        public void Invoke(int errorCode, nint returnObjectAsJson)
        {
            if (errorCode >= 0 && Marshal.PtrToStringUni(returnObjectAsJson) is { } json)
                completion.TrySetResult(json);
            else
                completion.TrySetException(new InvalidOperationException($"WebView2 answered 0x{errorCode:X8}."));
        }
    }
}
