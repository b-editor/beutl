using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// Brings the settings of the scene to the front, which the property tab shows while no element is selected.
internal static class ScenePanelHelper
{
    // The settings where a tab shows them now.
    public static ScenePanelViewModel? FindShown(IEditorContext editorContext)
        => editorContext.FindToolTab<ElementPropertyTabViewModel>(tab => tab.ScenePanel.Value is not null)?.ScenePanel.Value;

    public static ScenePanelViewModel? Show(IEditorContext editorContext)
    {
        editorContext.GetService<IEditorSelection>()?.SelectOnly([]);
        // A pinned tab keeps its element.
        if (editorContext.FindToolTab<ElementPropertyTabViewModel>(tab => !tab.IsPinned.Value) is not { } tab)
        {
            tab = new ElementPropertyTabViewModel(editorContext);
            if (!editorContext.OpenToolTab(tab))
            {
                tab.Dispose();
                return null;
            }
        }
        else
        {
            tab.Element.Value = null;
            editorContext.OpenToolTab(tab);
        }

        return tab.ScenePanel.Value;
    }
}
