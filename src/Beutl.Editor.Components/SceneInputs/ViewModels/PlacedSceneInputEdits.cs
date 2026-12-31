using Beutl.Editor.PropertyEditors;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.SceneInputs.ViewModels;

internal static class PlacedSceneInputEdits
{
    // To be called right before an edit that writes to what editor shows, rather than through IPropertyEditorMirror.Run. Such an
    // edit is repeated on what stands there in each other element, and a placement that still shows the scene's value for the
    // input holds nothing there yet. Does nothing for an editor of anything else.
    public static void Prepare(PropertyEditorViewModel editor) => editor.GetService<IPlacedSceneInputCommands>()?.KeepForEdit();
}
