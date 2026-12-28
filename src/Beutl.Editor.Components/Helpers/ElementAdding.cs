using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// Adds an element from somewhere else than the timeline, and tells the user when that fails.
internal static class ElementAdding
{
    // The cancellation token stops the add when the user switches editors while it is being prepared.
    public static async Task<ElementAddResult> AddAsync(
        IEditorContext editorContext, ElementDescription description, CancellationToken cancellationToken = default)
    {
        // An open timeline also scrolls to the new element and reports the failure itself.
        if (editorContext.FindToolTab<TimelineTabViewModel>() is { } timeline)
            return await timeline.AddElementWithResultAsync(description, cancellationToken);

        ElementAddResult result = await editorContext.GetRequiredService<IElementAdder>()
            .AddAsync([description], cancellationToken);
        if (!result.IsSuccess)
            SceneFileDrop.ReportFailure(editorContext.GetRequiredService<INotificationService>(), result.Failure);

        return result;
    }

    // Leaves the new element selected, so that the next effect goes on it. Returns whether it was added: an editor that is
    // closed while it is being prepared stops the add.
    public static async Task<bool> AddAndSelectAsync(IEditorContext editorContext, ElementDescription description)
    {
        try
        {
            ElementAddResult result = await AddAsync(editorContext, description);
            if (!result.IsSuccess) return false;

            editorContext.GetRequiredService<IEditorSelection>().Select(result.Items[0].PrimaryElement);
            return true;
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }

        return false;
    }
}
