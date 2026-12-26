using Avalonia.Platform;

namespace Beutl.Editor.Components.WebBrowserTab;

// NativeWebView cannot take a picture of its page, so each engine is asked for one through its own interface.
internal static class BrowserPageCapture
{
    // The visible part of the page as an encoded image, in the resolution it is drawn at.
    internal static Task<byte[]> CaptureAsync(IPlatformHandle? handle)
    {
        if (OperatingSystem.IsMacOS() && handle is IAppleWKWebViewPlatformHandle apple)
            return MacOSPageCapture.CaptureAsync(apple);
        if (OperatingSystem.IsWindows() && handle is IWindowsWebView2PlatformHandle windows)
            return WindowsPageCapture.CaptureAsync(windows);
        if (OperatingSystem.IsLinux() && handle is IGtkWebViewPlatformHandle gtk)
            return LinuxPageCapture.CaptureAsync(gtk);
        return Task.FromException<byte[]>(new NotSupportedException("This web view cannot take one."));
    }
}
