using Beutl.RuntimeComponents;

namespace Beutl.Services.StartupTasks;

// Has the software that Beutl needs from the start, such as FFmpeg, installed once the built-in extensions that need it are loaded, and
// later has what earlier versions left removed. Both go on after the startup.
public sealed class InstallComponentsTask : StartupTask
{
    public InstallComponentsTask(Startup startup, RuntimeComponentManager components)
    {
        Task = Task.Run(async () =>
        {
            await startup
                .GetTask<LoadPrimitiveExtensionTask>()
                .Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            components.Start();
        });
    }

    public override Task Task { get; }
}
