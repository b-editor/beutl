using Beutl.Api.Services.SettingsSync;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.StartupTasks;

// Starts settings sync once the startup's sign-in has finished, which runs a cycle when sync is on for that account. The
// cycle is not waited for, so a slow server does not hold the startup back.
internal sealed class SettingsSyncTask : StartupTask
{
    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncTask>();

    public SettingsSyncTask(AuthenticationTask authentication, SettingsSyncService? sync)
    {
        Task = Task.Run(async () =>
        {
            // Startup awaits every task from an async void method, so nothing may escape.
            try
            {
                await authentication.Task.ConfigureAwait(false);
            }
            catch
            {
                // AuthenticationTask reports its own failures; sync then waits for a sign-in.
            }

            try
            {
                sync?.Start();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not start settings sync.");
            }
        });
    }

    public override Task Task { get; }
}
