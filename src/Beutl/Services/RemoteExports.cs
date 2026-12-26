using Beutl.RemoteControl;

namespace Beutl.Services;

// Starts an export of a loaded project's scene for a phone and reports its progress (#49).
internal interface IRemoteExportHost
{
    Task<RemoteExport> StartExportAsync(
        string exportId,
        string projectId,
        string projectFile,
        string? scenePath,
        string ownerAccount,
        Action<RemoteExport> changed,
        CancellationToken cancellationToken
    );

    RemoteExport? GetExport(string exportId, string ownerAccount);

    RemoteExport? CancelExport(string exportId, string ownerAccount);

    void CancelRunningExports() { }
}

internal sealed class RemoteExports(
    RemoteProjectCatalog catalog,
    IRemoteExportHost host,
    Func<RemoteSession, string> accountOf,
    Action<string, RemoteExport> changed
)
{
    public void CancelRunningExports() => host.CancelRunningExports();

    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteExportMethods.Capability;
        methods.Add<RemoteExportStartParams, RemoteExport>(
            capability,
            RemoteExportMethods.Start,
            async (session, parameters, cancellationToken) =>
            {
                string file = await catalog.GetFileAsync(parameters.ProjectId, cancellationToken).ConfigureAwait(false);
                string exportId = Guid.NewGuid().ToString("N");
                string owner = accountOf(session);
                return await host.StartExportAsync(
                        exportId,
                        parameters.ProjectId,
                        file,
                        parameters.Scene,
                        owner,
                        update => changed(owner, update),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        );
        methods.Add<RemoteExportParams, RemoteExport>(
            capability,
            RemoteExportMethods.Status,
            (session, parameters, _) =>
                Task.FromResult(
                    host.GetExport(parameters.ExportId, accountOf(session))
                        ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The export is not available.")
                )
        );
        methods.Add<RemoteExportParams, RemoteExport>(
            capability,
            RemoteExportMethods.Cancel,
            (session, parameters, _) =>
                Task.FromResult(
                    host.CancelExport(parameters.ExportId, accountOf(session))
                        ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The export is not available.")
                )
        );
        methods.AddCapability(capability);
    }
}
