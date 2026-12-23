using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;

namespace Beutl.Editor.Components.Helpers;

public static class ClipboardHelper
{
    // Test seam: the headless test app has no application lifetime to find a window through, so a
    // test supplies a window's clipboard here.
    internal static IClipboard? OverrideClipboard { get; set; }

    public static IClipboard? GetClipboard()
    {
        return OverrideClipboard ?? AppHelper.GetTopLevel()?.Clipboard;
    }

    // Null when Avalonia handed back the very bitmap the app put on the clipboard, which is not the reader's to dispose.
    internal static async Task<Bitmap?> ToDisposeAfterReadingAsync(IClipboard clipboard, Bitmap read)
        => await clipboard.TryGetInProcessDataAsync() is { } own
           && ReferenceEquals(await own.TryGetValueAsync(DataFormat.Bitmap), read)
            ? null
            : read;
}
