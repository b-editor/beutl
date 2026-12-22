using Beutl.ViewModels;

namespace Beutl.Services;

internal sealed partial class AppRuntime
{
    // One queue for every window, so only one app-level run goes at a time.
    internal OutputQueueCoordinator OutputQueue { get; } = new();

    internal void AttachEditorService(EditorService editorService)
        => editorService.UseOutputQueue(OutputQueue);

    internal void DetachEditorService(EditorService editorService)
        => OutputQueue.Detach(editorService);

    internal OutputQueueViewModel? CreateOutputQueuePanel()
        => LastUsedWindow is { } window ? new OutputQueueViewModel(window.EditorService) : null;
}
