using Avalonia.Media;
using Reactive.Bindings;

namespace Beutl.Editor.Components.OutputTab;

// An export that runs now, of the queue of a scene or of an agent, as the editor lists them.
internal interface IRunningOutput
{
    // What tells the export apart from others of its scene: the name of its file.
    string Name { get; }

    // The scene's file and the name.
    string Title { get; }

    // The file this export publishes, or null when it names none. Another export keeps off it.
    string? DestinationFile { get; }

    bool IsByAgent { get; }

    // Another computer that it is for, or that makes it, as its row says it. Null for one of this computer.
    string? Computer => null;

    // No window started it, so it goes on when one of several closes.
    bool IsOfApp => false;

    // Another computer goes on with it when Beutl exits, and the next start gets what came of it.
    bool GoesOnElsewhere => false;

    // The output of a queue that it is for, when another computer makes it. The queue shows it itself.
    Guid? OutputId => null;

    // The thread of the Agent tab whose turn started the export. Null for the user's own, and for an agent outside Beutl.
    Guid? AgentThreadId { get; }

    // A frame of what it exports, on the UI thread. Null, or nothing in it, where there is none.
    IReadOnlyReactiveProperty<IImage?>? Picture => null;

    // Published from the threads the export runs on. Subscribed to on the UI thread alone.
    IReadOnlyReactiveProperty<OutputProgress> Progress { get; }

    // Cancels the export. Its queue goes on with the next one.
    void Stop();

    // Cancels the export, and its queue starts no other.
    void StopWithItsQueue();
}
