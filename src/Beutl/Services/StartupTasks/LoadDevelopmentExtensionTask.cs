using System.Collections.Concurrent;
using Beutl.Api.Services;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.StartupTasks;

// Loads the development builds that a reload left (b-editor/beutl#5386), which stay loaded across restarts. Unlike
// sideloads they load without asking: the user, or an agent they work with, reloaded them. After a crash, the user's
// choice to start without extensions holds for them too.
public sealed class LoadDevelopmentExtensionTask : StartupTask
{
    private readonly ILogger _logger = Log.CreateLogger<LoadDevelopmentExtensionTask>();

    public LoadDevelopmentExtensionTask(PackageManager manager, Startup startup)
    {
        Task = Task.Run(async () =>
        {
            using Activity? activity = Telemetry.StartActivity("LoadDevelopmentExtensionTask");
            CrashRecoveryPromptTask prompt = startup.GetTask<CrashRecoveryPromptTask>();
            await prompt.Task.ConfigureAwait(false);
            if (prompt.IsRestrictedMode) return;

            IReadOnlyList<LocalPackage> packages = manager.GetDevelopmentPackages();
            if (packages.Count == 0) return;

            await LoadInstalledExtensionTask.LoadPackagesAsync(
                packages,
                manager.Prepare,
                startup.GetTask<LoadInstalledExtensionTask>().Task,
                prepared => manager.Load(prepared),
                _logger,
                activity,
                Failures).ConfigureAwait(false);

            if (!Failures.IsEmpty)
            {
                try
                {
                    AfterLoadingExtensionsTask.ShowFailures(startup.Notifications, Failures.ToArray());
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Failed to show development build failures.");
                }
            }
        });
    }

    public override Task Task { get; }

    public ConcurrentBag<(LocalPackage, Exception)> Failures { get; } = [];
}
