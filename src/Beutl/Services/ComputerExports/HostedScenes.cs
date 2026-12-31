using Avalonia.Threading;
using Beutl.PreviewStreaming;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;

namespace Beutl.Services.ComputerExports;

// Finds the scenes of this computer that another one has it export.
internal interface IHostedScenes
{
    // Reads something of a scene on the thread that owns it. Throws a RemoteRpcException when there is no such scene.
    Task<T> ReadAsync<T>(RemoteComputerExportScene scene, Func<Scene, T> read, CancellationToken cancellationToken);
}

// Those of the projects that this computer lists for others. A project that nobody has open is loaded for it.
internal sealed class HostedScenes(RemoteProjectCatalog catalog, IRemoteProjectLoader loader, IRemoteSceneSource scenes) : IHostedScenes
{
    public async Task<T> ReadAsync<T>(RemoteComputerExportScene scene, Func<Scene, T> read, CancellationToken cancellationToken)
    {
        string file = await catalog.GetFileAsync(scene.ProjectId, cancellationToken).ConfigureAwait(false);
        RemoteLoadedProject project = await loader.LoadAsync(file, cancellationToken).ConfigureAwait(false);
        using (project.Lease)
        {
            RemotePlaybackScene found = await scenes.FindSceneAsync(file, scene.Scene, cancellationToken).ConfigureAwait(false)
                ?? throw new RemoteRpcException(RemoteErrorCodes.ProjectNotOpen, "The project was closed meanwhile.");
            return await Dispatcher.UIThread.InvokeAsync(() => read(found.Scene));
        }
    }
}
