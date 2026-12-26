using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// Adds an element from somewhere else than the timeline, and tells the user when that fails.
internal static class ElementAdding
{
    // The cancellation token stops the add when the user switches editors while it is being prepared.
    public static async Task AddAsync(
        IEditorContext editorContext,
        ElementDescription description,
        CancellationToken cancellationToken = default
    )
    {
        // An open timeline also scrolls to the new element and reports the failure itself.
        if (editorContext.FindToolTab<TimelineTabViewModel>() is { } timeline)
        {
            await timeline.AddElementWithResultAsync(description, cancellationToken);
            return;
        }

        ElementAddResult result = await editorContext
            .GetRequiredService<IElementAdder>()
            .AddAsync([description], cancellationToken);
        if (!result.IsSuccess)
            SceneFileDrop.ReportFailure(editorContext.GetRequiredService<INotificationService>(), result.Failure);
    }
}
