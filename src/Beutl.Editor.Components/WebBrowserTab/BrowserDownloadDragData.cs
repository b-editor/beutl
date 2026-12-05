using Avalonia.Input;

namespace Beutl.Editor.Components.WebBrowserTab;

// In-process only: the file a download button is saving for a drop that waits on it. A text item carries the file's
// address, so the drag also has a native format and starts on macOS.
internal sealed record BrowserDownloadDragData(string FileName, string SourceUrl, Task<string?> File)
{
    public static readonly DataFormat<BrowserDownloadDragData> Format =
        DataFormat.CreateInProcessFormat<BrowserDownloadDragData>("Beutl.BrowserDownload");
}
