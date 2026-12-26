using Beutl.Editor.Components.UndisplayableDataTab;
using Beutl.Editor.Components.UndisplayableDataTab.ViewModels;
using Beutl.Editor.Services;

namespace Beutl.ViewModels;

public partial class EditViewModel : IUndisplayableDataNavigator
{
    internal void OpenUndisplayableData()
    {
        if (IsDisposingOrDisposed)
            return;
        if (FindToolTab<UndisplayableDataViewModel>() is { } existing)
        {
            existing.Refresh();
            OpenToolTab(existing);
        }
        else
        {
            DockHost.OpenToolTabFromExtension(UndisplayableDataTabExtension.Instance, target: null);
        }
    }

    // The notice outlives a switch to another project, so this scene's own project comes back first.
    private async Task ActivateAndOpenUndisplayableDataAsync()
    {
        if (IsDisposingOrDisposed)
            return;
        if (Scene.Uri is not null && !await EditorService.ShowTabItemAsync(Scene))
            return;
        if (IsDisposingOrDisposed)
            return;
        OpenUndisplayableData();
    }

    void IUndisplayableDataNavigator.Locate(UndisplayableDataEntry entry)
    {
        if (entry.Scene is not { } scene)
            return;
        ((ISceneLocator)this).Locate(
            new SceneLocation
            {
                Scene = scene,
                Element = entry.Element,
                TargetObject = entry.TargetObject,
                PropertyOwner = entry.PropertyOwner,
                PropertyName = entry.PropertyName,
                TransitionEdge = entry.TransitionEdge,
                RootGraph = entry.RootGraph,
                ContainingGraph = entry.ContainingGraph,
                GraphNode = entry.GraphNode,
                Animation = entry.Animation,
                KeyFrame = entry.KeyFrame,
                Layer = entry.Layer,
                Marker = entry.Marker,
            },
            SceneLocateOptions.RevealDetails
        );
    }
}
