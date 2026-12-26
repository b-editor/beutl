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
    public LoadDevelopmentExtensionTask(PackageManager manager, Startup startup)
        : this(
            manager.GetDevelopmentPackages,
            manager.Prepare,
            () => startup.GetTask<LoadInstalledExtensionTask>().Task,
            prepared => manager.Load(prepared),
            async () =>
            {
                CrashRecoveryPromptTask prompt = startup.GetTask<CrashRecoveryPromptTask>();
                await prompt.Task.ConfigureAwait(false);
                return prompt.IsRestrictedMode;
            },
            failures => AfterLoadingExtensionsTask.ShowFailures(startup.Notifications, failures),
            Log.CreateLogger<LoadDevelopmentExtensionTask>()
        ) { }

    internal LoadDevelopmentExtensionTask(
        Func<IReadOnlyList<LocalPackage>> getPackages,
        Func<LocalPackage, PreparedPackage?> prepare,
        Func<Task> loadAfter,
        Action<PreparedPackage> load,
        Func<Task<bool>> isRestrictedMode,
        Action<IReadOnlyList<(LocalPackage, Exception)>> showFailures,
        ILogger logger
    )
    {
        Task = Task.Run(async () =>
        {
            using Activity? activity = Telemetry.StartActivity("LoadDevelopmentExtensionTask");
            if (await isRestrictedMode().ConfigureAwait(false))
                return;

            IReadOnlyList<LocalPackage> packages = getPackages();
            if (packages.Count == 0)
                return;

            await LoadInstalledExtensionTask
                .LoadPackagesAsync(packages, prepare, loadAfter(), load, logger, activity, Failures)
                .ConfigureAwait(false);

            if (!Failures.IsEmpty)
            {
                try
                {
                    showFailures(Failures.ToArray());
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Failed to show development build failures.");
                }
            }
        });
    }

    public override Task Task { get; }

    public ConcurrentBag<(LocalPackage, Exception)> Failures { get; } = [];
}
