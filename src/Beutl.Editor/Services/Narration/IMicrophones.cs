namespace Beutl.Editor.Services.Narration;

// The microphones of this computer. Everything can be called from any thread.
internal interface IMicrophones
{
    // The names of those that are there now, the one that the system uses by itself first.
    IReadOnlyList<string> GetNames();

    // Whether the user lets Beutl listen. Asks them where the system has not done so yet.
    Task<bool> RequestAccessAsync();

    // Whether the user has said no, which only the settings of the system can change.
    bool IsAccessDenied { get; }

    // Opens the page of the system's settings where access is given.
    void OpenAccessSettings();

    // Begins to listen, to the microphone that the system uses when there is none with the name. Null when that does not work.
    IMicrophoneInput? Open(string? name);
}

// A microphone that is listened to. Used on one thread at a time.
internal interface IMicrophoneInput : IDisposable
{
    int SampleRate { get; }

    // False once it has been unplugged.
    bool IsConnected { get; }

    // Takes what has come since the last time, up to the length of the buffer. Does not wait.
    int Read(Span<float> samples);
}
