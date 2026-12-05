using Reactive.Bindings;

namespace Beutl.Editor.Components.OutputTab;

// An export that runs now, of an output profile or of an agent, as the editor lists them.
internal interface IRunningOutput
{
    // What tells the export apart from others of its scene: the name of the profile, or of the file an agent exports.
    string Name { get; }

    // The scene's file and the name.
    string Title { get; }

    // The file this export publishes, or null when it names none. Another export keeps off it.
    string? DestinationFile { get; }

    bool IsByAgent { get; }

    // The thread of the Agent tab whose turn started the export. Null for a profile's, and for an agent outside Beutl.
    Guid? AgentThreadId { get; }

    // Published from the threads the export runs on. Subscribed to on the UI thread alone.
    IReadOnlyReactiveProperty<OutputProgress> Progress { get; }

    // Cancels the export, and starts no other where it is part of a run of the checked profiles.
    void StopWithItsRun();
}
