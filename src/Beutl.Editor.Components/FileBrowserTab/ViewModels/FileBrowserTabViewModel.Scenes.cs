using System.Collections.ObjectModel;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// The other scenes of the project, which can be put on the timeline as its media can.
public sealed partial class FileBrowserTabViewModel
{
    internal ObservableCollection<FileSystemItemViewModel> SceneItems { get; } = [];

    private void RefreshScenes()
    {
        var current = _editorContext.GetService<Scene>();
        Scene[] scenes =
        [
            .. current?.FindHierarchicalParent<Project>()?.Items.OfType<Scene>().Where(scene => scene != current && scene.Uri is { IsFile: true }) ?? [],
        ];
        FileSystemEnumerator.RefreshCollection(
            _thumbnails, SceneItems, scenes.Select(scene => new FileEntry(scene.Uri!.LocalPath, false) { Scene = scene }), includeChildren: false);
        for (int i = 0; i < scenes.Length; i++)
        {
            SceneItems[i].Name.Value = scenes[i].Name.Value;
            SceneItems[i].IconSymbol.Value = Icon.Filmstrip;
            SceneItems[i].DurationText.Value = MediaFileInfo.FormatDuration(scenes[i].Duration.Value.ToTimeSpan());
        }
    }

    // Shows the scene in the editor.
    internal void OpenScene(FileSystemItemViewModel item)
    {
        if (!_disposed && item.Entry.Scene is { } scene)
            _editorContext.GetService<ISceneLocator>()?.Locate(new SceneLocation { Scene = scene }, SceneLocateOptions.None);
    }
}
