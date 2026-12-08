using Refit;

namespace Beutl.Api.Clients;

public interface IPackagesClient
{
    [Get("/api/v3/packages/{name}")]
    Task<PackageResponse> GetPackage(string name, CancellationToken cancellationToken);

    // Adds the release a .nupkg makes to a project the signed-in user owns. The body is the archive itself.
    [Put("/api/v3/packages")]
    Task PublishPackage([Body] HttpContent package, CancellationToken cancellationToken);
}
