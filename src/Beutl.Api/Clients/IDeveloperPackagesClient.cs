using Refit;

namespace Beutl.Api.Clients;

// The owner's view of the signed-in user's Store projects, which the developer dashboard shows (b-editor/beutl-web#394).
// Releases are still added with IPackagesClient.PublishPackage.
internal interface IDeveloperPackagesClient
{
    [Get("/api/v3/developer/packages")]
    Task<DeveloperPackageSummaryResponse[]> GetPackages(CancellationToken cancellationToken);

    [Post("/api/v3/developer/packages")]
    Task<DeveloperPackageResponse> CreatePackage(
        [Body] CreateDeveloperPackageRequest body,
        CancellationToken cancellationToken
    );

    [Get("/api/v3/developer/packages/{name}")]
    Task<DeveloperPackageResponse> GetPackage(string name, CancellationToken cancellationToken);

    [Patch("/api/v3/developer/packages/{name}")]
    Task<DeveloperPackageResponse> UpdatePackage(
        string name,
        [Body] UpdateDeveloperPackageRequest body,
        CancellationToken cancellationToken
    );

    [Delete("/api/v3/developer/packages/{name}")]
    Task DeletePackage(string name, CancellationToken cancellationToken);

    // The body is the image itself.
    [Put("/api/v3/developer/packages/{name}/icon")]
    Task<DeveloperPackageIconResponse> SetIcon(
        string name,
        [Body] HttpContent image,
        CancellationToken cancellationToken
    );

    // The body is the image itself. The Store adds it last.
    [Post("/api/v3/developer/packages/{name}/screenshots")]
    Task<DeveloperScreenshotResponse> AddScreenshot(
        string name,
        [Body] HttpContent image,
        CancellationToken cancellationToken
    );

    [Put("/api/v3/developer/packages/{name}/screenshots/order")]
    Task<DeveloperScreenshotsResponse> ReorderScreenshots(
        string name,
        [Body] ReorderDeveloperScreenshotsRequest body,
        CancellationToken cancellationToken
    );

    [Delete("/api/v3/developer/packages/{name}/screenshots/{id}")]
    Task DeleteScreenshot(string name, string id, CancellationToken cancellationToken);

    [Patch("/api/v3/developer/packages/{name}/releases/{version}")]
    Task<DeveloperReleaseResponse> UpdateRelease(
        string name,
        string version,
        [Body] UpdateDeveloperReleaseRequest body,
        CancellationToken cancellationToken
    );

    [Delete("/api/v3/developer/packages/{name}/releases/{version}")]
    Task DeleteRelease(string name, string version, CancellationToken cancellationToken);
}
