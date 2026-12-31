using System.Text.RegularExpressions;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SubjectFraming;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Services;

internal sealed partial class SceneShapeCopier(EditorService editorService) : ISceneShapeCopier
{
    private bool _isCopying;

    public async Task CopyAsync(Scene scene, PixelSize frame, string ratio)
    {
        if (_isCopying || scene.FindHierarchicalParent<Project>() is not { Uri: { } projectUri } project) return;

        var notifications = editorService.AppServices.GetRequiredService<INotificationService>();
        // As with a new scene: a branch switch, for example, could replace the folder that the copy goes to.
        using IDisposable? open = editorService.TryBeginEditorFileOpen();
        if (open is null)
        {
            notifications.ShowWarning(Strings.DuplicateInOtherShape, MessageStrings.ProjectFilesBeingChanged);
            return;
        }

        _isCopying = true;
        try
        {
            if (project.FileGuard?.Check() == false) return;

            EditViewModel? editor = editorService.TryGetTabItem(scene, out EditorTabItem? tab) ? tab.Context.Value as EditViewModel : null;
            // The copies of the pages are to have what was done last.
            editor?.HtmlCompositions?.Flush();
            ObjectRegenerator.Regenerate(scene, out Scene copy);
            copy.SourceParts.CopyPartsFrom(scene.SourceParts);
            copy.SourceParts.CopyReadingsFrom(scene.SourceParts);
            var services = editor?.GetRequiredService<SceneRenderServices>()
                ?? new SceneRenderServices(
                    editorService.AppServices.GetRequiredService<FontManager>(), editorService.AppServices.GetRequiredService<Media.Decoding.DecoderRegistry>());
            // It opens the media, which can take a while.
            IReadOnlyList<Element> filling = await Task.Run(() => SceneReframer.Reframe(copy, frame, services));

            string name = FindName(project, Path.GetDirectoryName(projectUri.LocalPath)!, FindTitle(scene), ratio);
            copy.Name.Value = name;
            Uri file = UriHelper.CreateFromPath(Path.Combine(
                Path.GetDirectoryName(projectUri.LocalPath)!, name, $"{name}.{EditorConstants.SceneFileExtension}"));
            foreach (Element element in copy.Children)
                element.Uri = ElementFileNaming.GetUri(file, element.Id.Value);
            await Task.Run(() => ScenePageCopier.Copy(copy, Path.GetDirectoryName(file.LocalPath)!));
            CoreSerializer.StoreToUri(copy, file);
            // Keep the source tab selected until the new editor can inherit its layout.
            using (editorService.SuppressProjectItemActivation())
                ProjectPersistence.AddItemAndPersist(project, copy);

            editorService.ActivateNewScene(copy);
            if (filling.Count > 0 && editorService.TryGetTabItem(copy, out EditorTabItem? opened) && opened.Context.Value is EditViewModel created)
            {
                created.GetRequiredService<IEditorSelection>().Select(filling.MinBy(static element => element.Start.Value));
                created.GetService<SubjectFramingSession>()?.Start(filling, FramingWay.WhenNeeded);
            }
        }
        catch (Exception ex)
        {
            await ex.Handle(notifications);
        }
        finally
        {
            _isCopying = false;
        }
    }

    private static string FindTitle(Scene scene)
        => scene.Uri is { IsFile: true } uri ? Path.GetFileNameWithoutExtension(uri.LocalPath) : scene.Name.Value;

    // A colon cannot be in the name of a file on Windows. A copy of a copy does not collect the shapes of both.
    internal static string FindName(Project project, string folder, string title, string ratio)
    {
        string name = $"{ShapeSuffix.Replace(title, "")} {ratio.Replace(':', 'x')}";
        string unique = name;
        for (int number = 2; Path.Exists(Path.Combine(folder, unique)) || project.Items.Any(item => IsNamed(item, unique)); number++)
            unique = $"{name} {number}";
        return unique;

        static bool IsNamed(ProjectItem item, string name)
            => item.Uri is { IsFile: true } uri && string.Equals(Path.GetFileNameWithoutExtension(uri.LocalPath), name, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@" \d+x\d+( \d+)?$")]
    private static partial Regex ShapeSuffix { get; }
}
