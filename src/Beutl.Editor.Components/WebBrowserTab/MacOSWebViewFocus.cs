using System.Runtime.Versioning;
using Avalonia.Platform;
using static Beutl.Controls.ObjCRuntime;

namespace Beutl.Editor.Components.WebBrowserTab;

// WebKit makes a web view the window's first responder whenever a script focuses an element of its page, though the user
// may be typing elsewhere in the window, and though the web view may be out of sight.
[SupportedOSPlatform("macos")]
internal static class MacOSWebViewFocus
{
    // Whether only the user gives the page the keyboard, by clicking it. The elements of the page still take the focus
    // among themselves.
    internal static void SetUserOnly(IAppleWKWebViewPlatformHandle handle, bool userOnly)
    {
        nint webView = handle.GetWKWebViewRetained();
        if (webView == 0)
            return;
        try
        {
            // WebKit has no public way to say this.
            nint setter = Selector("_setShouldSuppressFirstResponderChanges:");
            if (SendBool(webView, Selector("respondsToSelector:"), setter))
                SendVoid(webView, setter, userOnly ? 1 : 0);
        }
        finally
        {
            SendVoid(webView, Selector("release"));
        }
    }
}
