using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Views.Dialogs;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Views;

internal sealed partial class WindowCommandHandlers
{
    private async Task OnExportSubtitles()
    {
        if (
            TopLevel.GetTopLevel(_view) is not Window window
            || _commands.EnabledSceneEditor is not { Scene: { } scene } editor
            || IsDialogOpen()
        )
        {
            return;
        }

        HashSet<Element> selection = [.. editor.GetRequiredService<IEditorSelection>().SelectedElements];
        var dialog = new ExportSubtitlesDialog(scene, selection.Count > 0);
        bool IsActive() =>
            !_disposables.IsDisposed
            && TopLevel.GetTopLevel(_view) == window
            && _commands.EnabledSceneEditor == editor
            && editor.Scene == scene;

        try
        {
            if (await ShowDialogAsync(dialog) != FAContentDialogResult.Primary || !IsActive())
                return;

            var format = dialog.Format;
            HashSet<int> layers = dialog.GetSelectedLayers();
            IEnumerable<Element> elements = dialog.UsesSelection
                ? scene.Children.Where(selection.Contains)
                : scene.Children.Where(element => layers.Contains(element.ZIndex.Value));
            (CaptionDocument document, int skipped) = SceneCaptionExporter.BuildDocument(elements, format.Id);
            string? skippedMessage = skipped > 0 ? string.Format(Strings.ExportSubtitles_SkippedClips, skipped) : null;
            if (document.Count == 0)
            {
                string message = skippedMessage is null
                    ? Strings.ExportSubtitles_NoText
                    : Strings.ExportSubtitles_NoText + Environment.NewLine + skippedMessage;
                Notifications.ShowWarning(Strings.ExportSubtitles, message);
                return;
            }

            byte[] bytes = _main.CaptionSerializer.Export(document, format.Id);
            string name = Path.GetFileNameWithoutExtension(scene.Uri?.LocalPath) ?? "subtitles";
            using IStorageFile? file = await window.StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions
                {
                    Title = Strings.ExportSubtitles,
                    SuggestedFileName = $"{name}.{format.Extension}",
                    DefaultExtension = format.Extension,
                    FileTypeChoices = [new FilePickerFileType(format.Name) { Patterns = [$"*.{format.Extension}"] }],
                }
            );
            if (file is null || !IsActive())
                return;

            await CaptionExportStorage.WriteAsync(file, bytes, CancellationToken.None);
            if (skippedMessage is null)
                Notifications.ShowSuccess(Strings.ExportSubtitles, MessageStrings.OperationCompletedSuccessfully);
            else
                Notifications.ShowWarning(Strings.ExportSubtitles, skippedMessage);
        }
        catch (CaptionExportException ex)
        {
            Notifications.ShowError(Strings.ExportSubtitles, ex.Message);
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }
}
