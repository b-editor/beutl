using Refit;

namespace Beutl.Api.Clients;

// The devices of the account that have connected to the remote control relay, online or not
// (docs/remote-control/README.md, "Published devices").
internal interface IRemoteDevicesClient
{
    [Get("/api/v3/remote/devices")]
    Task<RemoteDeviceListResponse> List([Header("Authorization")] string authorization, CancellationToken cancellationToken);

    [Patch("/api/v3/remote/devices/{fingerprint}")]
    Task<RenameRemoteDeviceResponse> Rename(
        [Header("Authorization")] string authorization, string fingerprint, [Body] RenameRemoteDeviceRequest request,
        CancellationToken cancellationToken);

    [Delete("/api/v3/remote/devices/{fingerprint}")]
    Task Delete([Header("Authorization")] string authorization, string fingerprint, CancellationToken cancellationToken);
}
