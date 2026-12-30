namespace Beutl.Editor.Components.FileBrowserTab.Services;

// Plays a sound file as it is, without an element or the project. The app has the sound device.
internal interface ISoundFilePlayer
{
    // In place of what is heard: a sound that was started in any tab, whose playback ends, or a scene in any window.
    ISoundFilePlayback Play(string path);

    // Ends the sound that is heard, in whichever tab it was started, and has closed its file once that is done. isMeant tells by its path
    // whether it is one that has to end.
    Task StopAsync(Func<string, bool>? isMeant = null);
}

// Disposing it stops the sound, and has closed the file once that is done.
internal interface ISoundFilePlayback : IAsyncDisposable
{
    // How much of the file has been heard, from 0 to 1.
    double Progress { get; }

    // Ends with the sound, and fails when the file or the sound device cannot be opened.
    Task Completion { get; }
}
