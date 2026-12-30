using Beutl.Extensibility;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;
using Reactive.Bindings;

namespace Beutl.Services.OtherComputers;

// The editor whose scene the export panel exports: one of this computer, or the stand-in for a scene on another one.
internal interface IExportEditor : IEditorContext
{
    Scene Scene { get; }

    EditorService EditorService { get; }

    // Null for a scene of this computer.
    SceneElsewhere? Elsewhere => null;

    // False when Scene lacks its last elements.
    bool HasAllElements => true;
}

// A scene that is on another computer, which exports it there. Name is for the files, QueueFile keeps the queue of its exports, and
// Picture is the file with a frame of it, once there is one.
internal sealed record SceneElsewhere(
    ExportComputer Computer, string ProjectId, string Path, string Name, string QueueFile, IReadOnlyReactiveProperty<string?> Picture)
{
    // For that computer. The stand-in here starts at zero, wherever the scene does.
    public RemoteComputerExportScene Describe(TimeRange? range) => new(
        ProjectId, Path, range is { } part ? new RemoteComputerExportRange(part.Start.ToSeconds(), part.Duration.ToSeconds()) : null);
}
