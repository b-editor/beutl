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

            string? file = promptTask.LastProjectFile;
            if (string.IsNullOrEmpty(file) || !File.Exists(file))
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

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                // The user closed the window the project was to open in, and goes on in another one.
                if (isWindowOpen())
                    await projectService.OpenProject(file);
                else
                    _logger.LogInformation("Skipping project restore: the window has closed.");
            });
        });
    }

    public override Task Task { get; }
}
