using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// Adds the files that the user picks to a scene, at the playhead.
internal static class MediaImport
{
    // Gives up when target has left its window by the time the picker closes, as the controls of an editor do once the window
    // shows another scene. canAdd says it for a target that stays.
    public static async Task PickAndAddAsync(
        IEditorContext editor, Scene scene, Control target, CaptionTemplateChooser captionChooser, Func<bool>? canAdd = null)
    {
        // A suspended editor takes no edits, as with drag and drop.
        if (TopLevel.GetTopLevel(target) is not { } topLevel || !editor.IsEnabled.Value) return;

        try
        {
            IReadOnlyList<IStorageFile> files = await topLevel.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions { AllowMultiple = true });
            using IDisposable fileOwnership = SharedFilePickerOptions.OwnStorageFiles(files);
            // A scene can be closed or switched, or its editor suspended by a pull, while the picker is open.
            if (!editor.IsEnabled.Value || TopLevel.GetTopLevel(target) != topLevel || canAdd?.Invoke() == false
                || SceneFileDrop.GetLocalPaths(files) is not { Length: > 0 } paths)
            {
                return;
            }

            (MediaTime start, int layer) = PlayheadPlacement.Find(editor, scene);
            await SceneFileDrop.AddAsync(
                editor, scene, paths, start, layer, target, captionChooser, editor.FindToolTab<TimelineTabViewModel>(),
                place: PlayheadPlacement.SkipLockedLayers);
        }
        catch (Exception ex)
        {
            await ex.Handle(editor.GetRequiredService<INotificationService>());
        }
    }
}
