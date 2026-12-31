using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

public partial class EditViewModel : IProjectScenes
{
    private Project Project => Scene.FindHierarchicalParent<Project>()
        ?? throw new InvalidOperationException("The scene is not in a project.");

    (string Name, Uri Uri) IProjectScenes.Reserve(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        // Windows takes no name that ends with a dot, and the others hide one that starts with it.
        string stem = string.Concat(name.Select(letter => invalid.Contains(letter) || letter is '/' or '\\' or ':' ? ' ' : letter)).Trim(' ', '.');
        if (stem.Length == 0) stem = Strings.Scene;
        string directory = Path.GetDirectoryName(Project.Uri!.LocalPath)!;
        string unique = stem;
        for (int number = 2; Path.Exists(Path.Combine(directory, unique)) || Project.Items.OfType<Scene>().Any(scene => scene.Name.Value == unique); number++)
            unique = $"{stem} {number}";
        return (unique, UriHelper.CreateFromPath(Path.Combine(directory, unique, $"{unique}.{EditorConstants.SceneFileExtension}")));
    }

    void IProjectScenes.Add(Scene scene)
    {
        using IDisposable open = ReserveProjectFiles();
        // The editor of this scene stays in front.
        using (EditorService.SuppressProjectItemActivation())
        {
            Project project = Project;
            // Undo left it where another scene shows it.
            if (project.Items.Contains(scene)) return;

            try
            {
                CoreSerializer.StoreToUri(scene, scene.Uri!);
                ProjectPersistence.AddItemAndPersist(project, scene);
            }
            catch
            {
                DeleteFiles(scene);
                throw;
            }
        }
    }

    // Its files go too, as those of a deleted element do.
    void IProjectScenes.Remove(Scene scene)
    {
        // It has been placed in another scene since.
        if (Project.Items.OfType<Scene>().Any(other => other != scene && Shows(other, scene))) return;

        try
        {
            using IDisposable open = ReserveProjectFiles();
            ProjectPersistence.RemoveItemAndPersist(Project, scene);
            DeleteFiles(scene);
        }
        catch (Exception ex) when (ex is not ProjectStateDivergedException)
        {
            // The rest of the undo brings the elements back, which matters more than a scene or a file that is left over.
            _logger.LogError(ex, "Failed to remove a scene that was made of elements. ({SceneId})", SceneId);
        }
    }

    private static bool Shows(Scene scene, Scene shown)
        => ChildObjects.Walk(scene.Children, static obj => obj is Scene).OfType<CoreObject>().SelectMany(static obj => obj.Properties)
            .OfType<IExpressionProperty<Scene?>>().Any(property => property.Expression is IReferenceExpression reference && reference.ObjectId == shown.Id.Value);

    private static void DeleteFiles(Scene scene)
    {
        foreach (Uri? uri in scene.Children.Select(static element => element.Uri).Append(scene.Uri))
        {
            if (uri is not { IsFile: true } || !File.Exists(uri.LocalPath)) continue;
            File.Delete(uri.LocalPath);
            OwnFileWrites.RecordDeleted(uri.LocalPath);
        }

        string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    HistoryManager? IProjectScenes.FindHistory(Scene scene)
        => EditorService.TryGetTabItem(scene, out EditorTabItem? tab) && tab.Context.Value is EditViewModel { IsDisposingOrDisposed: false } editor
            ? editor.HistoryManager
            : null;

    void IProjectScenes.Save(Scene scene) => CoreSerializer.StoreToUri(scene, scene.Uri!);

    private IDisposable ReserveProjectFiles()
        => EditorService.TryBeginEditorFileOpen() ?? throw new InvalidOperationException(MessageStrings.ProjectFilesBeingChanged);
}
