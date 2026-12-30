using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Graphics;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.Helpers;

internal static class SceneFileDrop
{
    private static readonly ILogger s_logger = Log.CreateLogger(nameof(SceneFileDrop));

    public static string[] GetLocalPaths(IEnumerable<IStorageItem>? items)
        => items?.OfType<IStorageFile>().Select(file => file.TryGetLocalPath()).OfType<string>().ToArray() ?? [];

    // The files that data holds, and those of the scenes that are dragged from the file tab.
    public static string[] GetLocalPaths(IDataTransfer data)
        => [.. GetLocalPaths(data.TryGetFiles()), .. data.TryGetValues(BeutlDataFormats.Scene) ?? []];

    public static bool CanHoldPaths(IDataTransfer data) => data.Contains(DataFormat.File) || data.Contains(BeutlDataFormats.Scene);

    // Null when nothing was added, which has been reported then.
    public static async Task<SceneFileImportResult?> AddAsync(
        IEditorContext editor,
        Scene scene,
        IReadOnlyList<string> files,
        MediaTime start,
        int layer,
        Control target,
        CaptionTemplateChooser captionChooser,
        TimelineTabViewModel? timeline,
        Point? position = null,
        StorageDragData? storage = null,
        Func<ElementDescription, ElementDescription>? place = null)
    {
        var notifications = editor.GetRequiredService<INotificationService>();
        try
        {
            using var fileWrite = storage is null ? null
                : HostProjectFileWriteAdmission.Resolve(editor)?.TryBeginProjectFileWrite();
            if (storage is not null && fileWrite is null)
            {
                notifications.ShowWarning(Strings.CloudStorage, Strings.FileBrowser_WorkspaceBusy);
                return null;
            }

            using var import = storage is null ? null : await storage.ImportToSceneAsync(scene);
            var importer = editor.GetRequiredService<SceneFileImporter>();
            SceneFileImportResult? result = await importer.AddAsync(
                scene, import?.Paths ?? files, start, layer, position,
                templates => captionChooser.ChooseAsync(target, templates), place);
            if (result is null) return null;

            if (!result.AddResult.IsSuccess)
            {
                ReportFailure(notifications, result.AddResult.Failure);
                return null;
            }

            if (import is not null)
            {
                foreach (ElementAddItemResult item in result.AddResult.Items.Take(result.FirstCaptionIndex))
                {
                    if (item.Description.Source is ElementSource.File file)
                    {
                        import.Retain(file.FileName);
                    }
                    else
                    {
                        // Templates can reference other resources from the same drop.
                        import.RetainAll();
                        break;
                    }
                }
            }

            Element scrollTarget = result.FirstCaption ?? result.AddResult.Items[0].PrimaryElement;
            timeline?.ScrollTo.Execute((scrollTarget.Range, scrollTarget.ZIndex.Value));
            importer.ReportSkippedCues(result.FilesWithSkippedCues);
            return result;
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Could not import dropped files into the scene.");
            if (storage is null)
                notifications.ShowError(Strings.AddElement, MessageStrings.UnexpectedError);
            else
                notifications.ShowError(Strings.CloudStorage, Strings.CloudStorageActionFailed);
        }

        return null;
    }

    internal static void ReportFailure(
        INotificationService notifications,
        ElementAddFailure? failure,
        ILogger? logger = null)
    {
        switch (failure)
        {
            case LockedElementLayerFailure:
                notifications.ShowWarning(Strings.Lock, Strings.LayerIsLocked);
                break;
            case ElementSceneNotSavedFailure:
                notifications.ShowWarning(Strings.AddElement, Strings.Paste_ProjectNotSaved);
                break;
            case ElementEditorSuspendedFailure:
                notifications.ShowWarning(Strings.AddElement, Strings.Output_WorkspaceBusy);
                break;
            case SceneNotInProjectFailure:
                notifications.ShowWarning(Strings.AddElement, Strings.AddElement_SceneNotInProject);
                break;
            case UnsupportedElementSourceFailure unsupported:
                (logger ?? s_logger).LogWarning("Skipped an unsupported element source: {FailureId}", unsupported.Id);
                notifications.ShowWarning(Strings.AddElement, Strings.Unsupported);
                break;
            default:
                (logger ?? s_logger).LogError(
                    failure?.Exception,
                    "Failed to add elements: {FailureId}",
                    failure?.Id);
                notifications.ShowError(Strings.AddElement, MessageStrings.UnexpectedError);
                break;
        }
    }
}
