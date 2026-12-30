namespace Beutl.Editor.Components.FileBrowserTab.Services;

// Plays a sound file as it is, without an element or the project. The app has the sound device.
internal interface ISoundFilePlayer
{
    // In place of the sound that was played last, whose playback ends.
    ISoundFilePlayback Play(string path);
}

// Disposing it stops the sound, and has closed the file once that is done.
internal interface ISoundFilePlayback : IAsyncDisposable
{
    // How much of the file has been heard, from 0 to 1.
    double Progress { get; }

    // Ends with the sound, and fails when the file or the sound device cannot be opened.
    Task Completion { get; }
}
