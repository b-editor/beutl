using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services;

// Writes a loaded project, shown or not, into a package, with its edits, which are saved first.
internal sealed class ProjectPackageExporter(ProjectService projectService, EditorService editorService)
{
    private static readonly ILogger s_logger = Log.CreateLogger<ProjectPackageExporter>();

    // isWanted is asked once no project can be opened or closed any more. shownTab is the scene whose frame becomes the
    // project's picture, if it is one of the project. It is the scene of the main window when none is given.
    internal async Task<ExportResult> ExportAsync(
        Project project,
        string outputPath,
        Func<bool> isWanted,
        IProgress<(string Message, double Progress)>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyReactiveProperty<EditorTabItem?>? shownTab = null)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(
                () => ExportAsync(project, outputPath, isWanted, progress, cancellationToken, shownTab));
        }

        cancellationToken.ThrowIfCancellationRequested();
        // The transition is held only while the export sets up, so the user can switch to another loaded project
        // during the copy. The guards taken meanwhile keep this project's files, editors and model stable until the
        // copy ends: a close of the project waits for the package export, and a worktree mutation is refused.
        var guards = new Stack<IDisposable>();
        Media.FontManager? fonts = null;
        ExportResult result;
        try
        {
            await projectService.RunExclusiveOfTransitionsAsync(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!isWanted())
                    return;

                // The export holds and suspends only this project's files and editors.
                EditorWorkspace workspace = editorService.WorkspaceFor(project);
                guards.Push(workspace.BeginPackageExport());
                guards.Push(workspace.BeginObservedOutputOperation());
                EditViewModel[] editors = [.. workspace.TabItems.Select(tab => tab.Context.Value).OfType<EditViewModel>()];

                // The frame on screen, unless it is playing, goes into the package as the project's picture, for a
                // template made from it.
                EditViewModel? shown =
                    (shownTab ?? editorService.SelectedTabItem).Value?.Context.Value
                        is EditViewModel { Player.IsPlaybackActive: false } selected
                    && editors.Contains(selected)
                        ? selected
                        : null;

                // Suspended before anything is awaited, so no edit lands between the request and the copy.
                guards.Push(workspace.SuspendEditors());
                if (shown is not null && project.Uri is { IsFile: true } projectUri)
                    await ProjectThumbnailService.CaptureAndSaveAsync(
                        shown, projectUri.LocalPath, projectService.Sessions.Ledger, cancellationToken);

                guards.Push(await workspace.BeginProjectFileWriteAsync(cancellationToken));
                foreach (EditViewModel editor in editors)
                {
                    editor.HistoryManager.FlushPendingMutations();
                    editor.HistoryManager.Commit();
                    // And each scene's layout as it is now. The layout is extra in a package, so the export goes on
                    // without it.
                    try
                    {
                        editor.SaveViewState();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        s_logger.LogWarning(ex, "Failed to save the dock layout of a scene for the package.");
                    }
                }

                if (!await editorService.SaveProjectFilesAsync(project, cancellationToken))
                    throw new IOException(MessageStrings.FileSaveException);

                fonts = projectService.GetFonts(project);
            }, cancellationToken);

            result = fonts is null
                ? new ExportResult(false, [])
                : await ProjectPackageService.Current.ExportAsync(project, fonts, editorService.AppServices.GetRequiredService<DecoderRegistry>(), outputPath, progress, cancellationToken);
        }
        catch (Exception failure)
        {
            ReleaseExportGuards(guards, failure, s_logger);
            throw;
        }

        ReleaseExportGuards(guards, null, s_logger);
        return result;
    }

    // Releases every guard, last taken first, even when one fails, so a failed release never keeps the package-export
    // guard held and a close of the project waiting for it. The failures are logged when the export already failed,
    // so its own exception reaches the caller, and thrown together otherwise.
    internal static void ReleaseExportGuards(Stack<IDisposable> guards, Exception? exportFailure, ILogger logger)
    {
        List<Exception>? failures = null;
        while (guards.TryPop(out IDisposable? guard))
        {
            try
            {
                guard.Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is null)
            return;

        if (exportFailure is null)
            throw new AggregateException(failures);

        foreach (Exception failure in failures)
            logger.LogError(failure, "Failed to release a guard of a package export that had failed.");
    }
}
