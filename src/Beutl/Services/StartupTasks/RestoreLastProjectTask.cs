using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.StartupTasks;

public sealed class RestoreLastProjectTask : StartupTask
{
    private readonly ILogger<RestoreLastProjectTask> _logger = Log.CreateLogger<RestoreLastProjectTask>();

    // isWindowOpen says on the UI thread whether the window of projectService is still open.
    public RestoreLastProjectTask(Startup startup, ProjectService projectService, Func<bool> isWindowOpen)
        : this(startup, projectService, isWindowOpen, static () => null) { }

    // openWindow opens another main window beside that of projectService, on the UI thread, and returns its project service,
    // or null when none opens. Without one only the first project comes back.
    internal RestoreLastProjectTask(
        Startup startup,
        ProjectService projectService,
        Func<bool> isWindowOpen,
        Func<ProjectService?> openWindow
    )
    {
        Task = Task.Run(async () =>
        {
            using Activity? activity = Telemetry.StartActivity("RestoreLastProjectTask");

            LoadInstalledExtensionTask loadTask = startup.GetTask<LoadInstalledExtensionTask>();
            await loadTask.Task;

            CrashRecoveryPromptTask promptTask = startup.GetTask<CrashRecoveryPromptTask>();
            await promptTask.Task;

            if (!promptTask.RestoreLastProject)
            {
                return;
            }

            string[] files = [.. promptTask.ProjectFilesToRestore.Where(File.Exists)];
            if (files.Length == 0)
            {
                _logger.LogInformation("Skipping project restore: file is unavailable.");
                return;
            }

            if (projectService.CurrentProject.Value is not null)
            {
                return;
            }

            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime)
            {
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
                RestoreAsync(files, projectService, isWindowOpen, openWindow, _logger)
            );
        });
    }

    public override Task Task { get; }

    // Opens the first project in the window of first, and each other one in a window of its own beside it, one after the
    // other. A window that opens comes to the front, so the window of the last project, which was used last before the crash,
    // ends up in front. Used on the UI thread.
    internal static async Task RestoreAsync(
        IReadOnlyList<string> files,
        ProjectService first,
        Func<bool> isWindowOpen,
        Func<ProjectService?> openWindow,
        ILogger logger
    )
    {
        // The user closed the window the project was to open in, and goes on in another one.
        if (!isWindowOpen())
        {
            logger.LogInformation("Skipping project restore: the window has closed.");
            return;
        }

        // Until each has had its try, a crash while one of them opens offers all of them again.
        LoadedProjects ledger = first.Sessions.Ledger;
        ledger.RecoveringProjectFiles = [.. files];
        try
        {
            await first.OpenProject(files[0]);
            for (int i = 1; i < files.Count; i++)
            {
                ledger.RecoveringProjectFiles = [.. files.Skip(i)];
                // None opens beside a window that has closed meanwhile, or while Beutl is about to exit.
                if (openWindow() is not { } projects)
                {
                    logger.LogInformation(
                        "Skipping the restore of {Count} more projects: no other window opens.",
                        files.Count - i
                    );
                    return;
                }

                await projects.OpenProject(files[i]);
            }
        }
        finally
        {
            ledger.RecoveringProjectFiles = [];
            first.RememberWindowProjects();
        }
    }
}
