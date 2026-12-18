using Beutl.RemoteControl;

namespace Beutl.Services;

// Starts an export of a loaded project's scene for a phone and reports its progress (#49).
internal interface IRemoteExportHost
{
    Task<RemoteExport> StartExportAsync(string exportId, string projectId, string projectFile, string? scenePath,
        Action<RemoteExport> changed, CancellationToken cancellationToken);

    RemoteExport? GetExport(string exportId);

    RemoteExport? CancelExport(string exportId);
}

internal sealed class RemoteExports(RemoteProjectCatalog catalog, IRemoteExportHost host, Action<RemoteExport> changed)
{
    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteExportMethods.Capability;
        methods.Add<RemoteExportStartParams, RemoteExport>(capability, RemoteExportMethods.Start,
            async (_, parameters, cancellationToken) =>
            {
                string file = await catalog.GetFileAsync(parameters.ProjectId, cancellationToken).ConfigureAwait(false);
                string exportId = Guid.NewGuid().ToString("N");
                return await host.StartExportAsync(exportId, parameters.ProjectId, file, parameters.Scene, changed,
                    cancellationToken).ConfigureAwait(false);
            });
        methods.Add<RemoteExportParams, RemoteExport>(capability, RemoteExportMethods.Status,
            (_, parameters, _) => Task.FromResult(
                host.GetExport(parameters.ExportId)
                ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The export is not available.")));
        methods.Add<RemoteExportParams, RemoteExport>(capability, RemoteExportMethods.Cancel,
            (_, parameters, _) => Task.FromResult(
                host.CancelExport(parameters.ExportId)
                ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The export is not available.")));
        methods.AddCapability(capability);
    }
}
