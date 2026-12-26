namespace Beutl.Editor.Components.WebBrowserTab;

// A file an agent saves through a tab: one it named, or the next one the page starts. It waits until the tab's
// download takes it, and lasts until the agent asks for another.
internal sealed class BrowserAgentDownload(string directory)
{
    private CancellationTokenSource? _transfer;

    internal string Directory { get; } = directory;

    internal bool IsWaiting { get; private set; } = true;

    internal bool IsRunning => !IsWaiting && FilePath == null && Error == null;

    internal string? FileName { get; private set; }

    internal string? FilePath { get; private set; }

    internal string? Error { get; private set; }

    internal (long Received, long? Total) Progress { get; set; }

    // The agent has been told how it ended.
    internal bool IsReported { get; set; }

    internal void Start(string fileName, CancellationTokenSource transfer)
    {
        IsWaiting = false;
        FileName = fileName;
        _transfer = transfer;
    }

    internal void Complete(string file)
    {
        FilePath = file;
        FileName = Path.GetFileName(file);
        long size = new FileInfo(file).Length;
        Progress = (size, size);
        _transfer = null;
    }

    internal void Fail(string error)
    {
        IsWaiting = false;
        if (FilePath == null)
            Error ??= error;
        _transfer = null;
    }

    internal void Cancel()
    {
        if (IsRunning)
            _transfer?.Cancel();
        else if (IsWaiting)
            Fail(Strings.WebDownloadCanceled);
    }
}
