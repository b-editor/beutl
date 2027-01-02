namespace Beutl.Editor.Components.FileBrowserTab.Services;

// The tab beside the preview of the scene that plays one video file at a time and lets the user choose the part of it to use.
internal interface IVideoFilePreview
{
    // Whether the tab is in front with this file in it.
    bool Shows(string path);

    // Opens the tab with the file in front and plays it. The focus stays where it is.
    void Open(string path);

    // Another file was selected: an open tab shows that one from now on.
    void Follow(string path);

    void TogglePlaying();

    void MarkStart();

    void MarkEnd();

    Task AddAsync();

    // Closes the tab where its file is one that is meant, in whichever editor. The files are closed once that is done.
    Task CloseAsync(Func<string, bool> isMeant);
}
