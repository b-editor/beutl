using Avalonia.Threading;
using Beutl.Editor.Components.Helpers;
using Reactive.Bindings;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// A shared media folder that this computer has a name for, or that the project uses, but whose files are not here.
internal sealed class MissingSharedFolderViewModel(string name, string? remote)
{
    public string Name { get; } = name;

    // Where it can be downloaded from, or null when only the user knows where the folder is.
    public string? Remote { get; } = remote;

    public bool CanDownload => Remote != null;

    // Said before a download, as the project that names the source can come from someone else.
    public string? RemoteText { get; } = remote != null ? string.Format(MissingMediaStrings.RemoteLabel, remote) : null;

    public ReactivePropertySlim<SharedMediaDownload?> Download { get; } = new();

    public ReactivePropertySlim<bool> IsDownloading { get; } = new();

    public ReactivePropertySlim<double> Progress { get; } = new();

    public ReactivePropertySlim<bool> IsProgressUnknown { get; } = new(true);

    // What the row says about the folder: that it is not here, or how far its download is.
    public ReactivePropertySlim<string> Status { get; } = new(SettingsStrings.SharedMediaFolder_NotOnThisComputer);

    // Follows the download until another one, or null, is shown.
    public void Show(SharedMediaDownload? download)
    {
        if (!ReferenceEquals(Download.Value, download))
        {
            Download.Value?.Changed -= OnDownloadChanged;
            Download.Value = download;
            download?.Changed += OnDownloadChanged;
        }

        IsDownloading.Value = download != null;
        IsProgressUnknown.Value = download?.Percentage == null;
        Progress.Value = download?.Percentage ?? 0;
        Status.Value = download switch
        {
            null => SettingsStrings.SharedMediaFolder_NotOnThisComputer,
            { IsCanceling: true } => SettingsStrings.SharedMediaFolder_DownloadCanceling,
            { ProgressText: { Length: > 0 } text } => text,
            _ => SettingsStrings.SharedMediaFolder_DownloadPreparing,
        };
    }

    // Raised on the thread of the download, for each step of it.
    private void OnDownloadChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (ReferenceEquals(sender, Download.Value))
            Show(Download.Value);
    });
}
