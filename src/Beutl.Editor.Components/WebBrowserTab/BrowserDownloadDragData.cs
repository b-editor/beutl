using Avalonia.Input;

namespace Beutl.Editor.Components.WebBrowserTab;

// In-process only: the file a download button is saving for a drop that waits on it. A text item carries the file's
// address, so the drag also has a native format and starts on macOS.
internal sealed record BrowserDownloadDragData(string FileName, string SourceUrl, Task<string?> File)
{
    public static readonly DataFormat<BrowserDownloadDragData> Format =
        DataFormat.CreateInProcessFormat<BrowserDownloadDragData>("Beutl.BrowserDownload");

    // The file once the button has saved it, or null when the download failed or the file is gone.
    internal async Task<string?> GetSavedFileAsync()
    {
        string? file;
        try
        {
            file = await File;
        }
        catch (Exception)
        {
            return null;
        }

        return !string.IsNullOrEmpty(file) && System.IO.File.Exists(file) ? file : null;
    }
}
