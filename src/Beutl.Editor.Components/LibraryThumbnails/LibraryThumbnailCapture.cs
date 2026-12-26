using Beutl.Editor.Services;
using Beutl.Editor.Services.LibraryThumbnails;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.LibraryThumbnails;

// What a picker's thumbnails show types on: an effect picker the element it adds to, and a transition picker the
// edge it sets. Each reads the content when it captures, not when it is made. The library's thumbnails show the
// preview's frame through LibraryPreviewCapture.
internal static class LibraryThumbnailCapture
{
    // The edited property's element at the playhead without `hidden`, the object the picker edits; null outside one.
    public static Func<CancellationToken, Task<LibraryThumbnailSubject?>>? ForObject(
        IServiceProvider? editor,
        ICoreObject? hidden = null
    )
    {
        if (editor?.GetService(typeof(Element)) is not Element element)
            return null;

        var clock = editor.GetService(typeof(IEditorClock)) as IEditorClock;
        Guid? hiddenId = hidden?.Id.Value;
        return cancellationToken =>
            LibraryThumbnailSubject.CaptureElementAsync(
                editor.GetRequiredService<SceneRenderServices>(),
                element,
                clock?.CurrentTime.Value ?? element.Start.Value,
                hiddenId,
                cancellationToken
            );
    }

    // Both sides of an element's edge.
    public static Func<CancellationToken, Task<LibraryThumbnailSubject?>>? ForEdge(
        Element? element,
        ElementEdge edge,
        IServiceProvider editor
    )
    {
        if (element == null)
            return null;

        return cancellationToken =>
            LibraryThumbnailSubject.CaptureEdgeAsync(
                editor.GetRequiredService<SceneRenderServices>(),
                element,
                edge,
                cancellationToken
            );
    }
}
