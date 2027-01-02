using Avalonia.Controls;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// Puts files on the timeline without a drag, at the playhead.
public sealed partial class FileBrowserTabViewModel
{
    // What a double click and Enter do with a file, which the menu offers both of.
    internal bool AddsOnDoubleClick
        => _editorContext.GetService<GlobalConfiguration>()?.EditorConfig.FileDoubleClickAction.Value != FileDoubleClickAction.OpenWithDefaultApp;

    internal bool CanAdd(FileSystemItemViewModel item)
        => !item.IsDirectory
            && !item.IsMissing.Value
            && _editorContext.GetService<Scene>() != null
            && (item.Kind != null || _thumbnails.IsObjectTemplateFile(item.FullPath));

    // target is where a menu opens that asks for the style of subtitles.
    internal async Task AddAsync(IReadOnlyList<FileSystemItemViewModel> items, Control target, CaptionTemplateChooser captionChooser)
    {
        // A suspended editor takes no edits, as with drag and drop.
        if (_disposed || !_editorContext.IsEnabled.Value || _editorContext.GetService<Scene>() is not { } scene) return;

        string[] files = [.. items.Where(CanAdd).Select(item => item.FullPath)];
        if (files.Length == 0) return;

        (MediaTime start, int layer) = PlayheadPlacement.Find(_editorContext, scene);
        SceneFileImportResult? result = await SceneFileDrop.AddAsync(
            _editorContext, scene, files, start, layer, target, captionChooser, _editorContext.FindToolTab<TimelineTabViewModel>(),
            place: PlayheadPlacement.SkipLockedLayers);
        // The properties then show the inputs of a scene, which are what is set next.
        Element[] placed = [.. result?.AddResult.Items.Select(item => item.PrimaryElement).Where(element => element.Objects.Any(content => content is SceneDrawable)) ?? []];
        if (placed.Length > 0)
            _editorContext.GetRequiredService<IEditorSelection>().SelectedElements.Replace(placed);
    }

    internal Task ImportMediaAsync(Control target, CaptionTemplateChooser captionChooser)
        => _editorContext.GetService<Scene>() is { } scene
            ? MediaImport.PickAndAddAsync(_editorContext, scene, target, captionChooser)
            : Task.CompletedTask;
}
