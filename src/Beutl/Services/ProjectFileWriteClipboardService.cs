using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Services;

internal sealed class ProjectFileWriteClipboardService(
    EditorWorkspace workspace,
    IElementClipboardService inner,
    CancellationToken lifetime = default) : IElementClipboardService
{
    public Task<bool> CopyAsync(IReadOnlyList<Element> elements)
    {
        return inner.CopyAsync(elements);
    }

    public async Task<bool> CutAsync(
        Scene scene,
        IReadOnlyList<Element> elements,
        bool ripple = false)
    {
        using IProjectFileWriteLease? fileWrite = await BeginWriteAsync(Strings.Cut);
        if (fileWrite is null)
        {
            return false;
        }

        return await inner.CutAsync(scene, elements, ripple);
    }

    public Task<ElementPasteOutcome> PasteAsync(
        Scene scene,
        MediaTime clickedFrame,
        int clickedLayer)
        => PasteCoreAsync(scene, clickedFrame, clickedLayer, skipsLocks: false);

    public Task<ElementPasteOutcome> PasteSkippingLocksAsync(Scene scene, MediaTime start, int layer)
        => PasteCoreAsync(scene, start, layer, skipsLocks: true);

    private async Task<ElementPasteOutcome> PasteCoreAsync(
        Scene scene,
        MediaTime clickedFrame,
        int clickedLayer,
        bool skipsLocks)
    {
        using IProjectFileWriteLease? fileWrite = await BeginWriteAsync(Strings.Paste);
        if (fileWrite is null)
        {
            return ElementPasteOutcome.Empty;
        }

        return skipsLocks
            ? await inner.PasteSkippingLocksAsync(scene, clickedFrame, clickedLayer)
            : await inner.PasteAsync(scene, clickedFrame, clickedLayer);
    }

    private async ValueTask<IProjectFileWriteLease?> BeginWriteAsync(string title)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        using var dismissal = new CancellationTokenSource();
        try
        {
            ValueTask<IProjectFileWriteLease?> pending = workspace.TryBeginProjectFileWriteAsync(cancellation.Token);
            if (!pending.IsCompleted)
            {
                Task<IProjectFileWriteLease?> wait = pending.AsTask();
                await Task.WhenAny(wait, Task.Delay(TimeSpan.FromMilliseconds(500), dismissal.Token));
                if (!wait.IsCompleted)
                {
                    workspace.Owner.AppServices.GetRequiredService<INotificationService>().Show(new Notification(title, Strings.Clipboard_WaitingForSave,
                        Expiration: Timeout.InfiniteTimeSpan,
                        Actions: [new NotificationAction(Strings.Cancel, cancellation.Cancel)], IsClosable: false)
                    {
                        CancellationToken = dismissal.Token
                    });
                }
                return await wait;
            }
            return await pending;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return null; }
        finally { dismissal.Cancel(); }
    }
}
