using System.Collections.ObjectModel;
using Beutl.Audio;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.ProjectSystem;
using Beutl.Services;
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

    // As a new element at the playhead, and a second one with the sound of the scene where it has any.
    private async Task AddSceneAsync(Scene added, Scene scene)
    {
        (MediaTime start, int layer) = PlayheadPlacement.Find(_editorContext, scene);
        var descriptions = new List<ElementDescription>
        {
            Describe(layer, () => new SceneDrawable { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(added.Id.Value) } }),
        };
        if (added.Children.SelectMany(element => element.Objects).Any(content => content is Sound))
            descriptions.Add(Describe(layer + 1, () => new SceneSound { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(added.Id.Value) } }));

        ElementAddResult result = await _editorContext.GetRequiredService<IElementAdder>().AddAsync([.. descriptions], CancellationToken.None);
        if (result.IsSuccess)
            _editorContext.GetRequiredService<IEditorSelection>().SelectedElements.Replace(result.Items.Select(item => item.PrimaryElement).ToArray());
        else
            SceneFileDrop.ReportFailure(_editorContext.GetRequiredService<INotificationService>(), result.Failure);

        ElementDescription Describe(int at, Func<EngineObject> create)
            => new(start, added.Duration.Value, at, new ElementSource.EngineObject(create), added.Name.Value);
    }

    // Shows the scene in the editor.
    internal void OpenScene(FileSystemItemViewModel item)
    {
        if (!_disposed && item.Entry.Scene is { } scene)
            _editorContext.GetService<ISceneLocator>()?.Locate(new SceneLocation { Scene = scene }, SceneLocateOptions.None);
    }
}
