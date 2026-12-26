using System.IO.Compression;
using System.Net.Http.Headers;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using NuGet.Packaging;
using NuGet.Versioning;
using Refit;

namespace Beutl.Api.Services;

// A release read from a .nupkg. It keeps the archive, so that what was checked is what is sent, even when the file
// changes in between.
internal sealed class PackageToPublish(byte[] archive, LocalPackage package)
{
    public byte[] Archive { get; } = archive;

    public string Id => package.Name;

    public string Version => package.Version;
}

internal enum PackagePublishFailure
{
    SignInRequired,
    InvalidPackage,
    TooLarge,
    PackageNotFound,
    NotOwner,
    VersionExists,
    QuotaExceeded,
    Failed,
}

internal sealed class PackagePublishException(PackagePublishFailure failure, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public PackagePublishFailure Failure { get; } = failure;
}

// Publishes a release to the Beutl Store with the signed-in user's session, never with a key of its own
// (b-editor/beutl#5388). The Store adds releases only to projects that already exist; StoreProjects creates a missing one.
internal static class PackagePublisher
{
    // The Store's limit for one archive.
    internal const long MaxBytes = 90L * 1024 * 1024;

    internal static string DashboardUrl(string packageId) =>
        $"{BeutlApiApplication.BaseUrl}/dashboard/developer/projects/{Uri.EscapeDataString(packageId)}";

    internal static async Task<PackageToPublish> ReadAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            throw new PackagePublishException(PackagePublishFailure.InvalidPackage, $"There is no file at '{path}'.");
        if (file.Length > MaxBytes)
            throw TooLarge();

        byte[] archive = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        if (archive.Length > MaxBytes)
            throw TooLarge();

        LocalPackage package;
        try
        {
            using var stream = new MemoryStream(archive, writable: false);
            using var zip = new ZipArchive(stream);
            // The manifest the Store reads: the one .nuspec at the root, so that what is shown is what it publishes.
            ZipArchiveEntry[] manifests =
            [
                .. zip.Entries.Where(entry =>
                    !entry.FullName.Contains('/')
                    && !entry.FullName.Contains('\\')
                    && entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)
                ),
            ];
            if (manifests.Length != 1)
            {
                throw new PackagePublishException(
                    PackagePublishFailure.InvalidPackage,
                    $"'{path}' must hold one .nuspec at its root."
                );
            }

            using Stream manifest = manifests[0].Open();
            package = new LocalPackage(new NuspecReader(manifest));
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or PackagePublishException))
        {
            throw new PackagePublishException(
                PackagePublishFailure.InvalidPackage,
                $"'{path}' is not a NuGet package.",
                ex
            );
        }

        if (string.IsNullOrEmpty(package.Name) || string.IsNullOrEmpty(package.Version))
            throw new PackagePublishException(
                PackagePublishFailure.InvalidPackage,
                $"'{path}' has no package ID or version."
            );
        return new PackageToPublish(archive, package);
    }

    // Refuses a version the project already has, so that the refusal comes back without uploading the archive. The Store
    // checks again when it is sent.
    internal static void RequireNewVersion(PackageToPublish package, IEnumerable<string> versions)
    {
        if (HasVersion(package, versions))
            throw VersionExists(package);
    }

    // Whether one of versions is the package's version, written in any form NuGet reads as the same.
    internal static bool HasVersion(PackageToPublish package, IEnumerable<string> versions)
    {
        NuGetVersion version = NuGetVersion.Parse(package.Version);
        return versions.Any(existing => NuGetVersion.TryParse(existing, out NuGetVersion? other) && other == version);
    }

    // Sends the release with the session of the user signed in now; the Store checks ownership again.
    internal static async Task PublishAsync(
        BeutlApiApplication app,
        PackageToPublish package,
        CancellationToken cancellationToken
    )
    {
        await RequireUserAsync(app, cancellationToken).ConfigureAwait(false);
        using var content = new ByteArrayContent(package.Archive);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        try
        {
            await app.Packages.PublishPackage(content, cancellationToken).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            throw await TranslateAsync(ex, package).ConfigureAwait(false);
        }
    }

    // The user signed in now, with a token the Store accepts: an expired one is refreshed first.
    internal static async Task<AuthenticatedUser> RequireUserAsync(
        BeutlApiApplication app,
        CancellationToken cancellationToken
    )
    {
        if (app.AuthenticatedUser.Value is { } user)
        {
            try
            {
                await user.RefreshAsync(cancellationToken).ConfigureAwait(false);
            }
            // A refresh the server rejects ends the sign-in, and a session that ended meanwhile is gone too.
            catch (Exception ex)
                when (ex is AuthenticationRequiredException
                    || (ex is ApiException && app.AuthenticatedUser.Value is null)
                )
            {
                throw new PackagePublishException(
                    PackagePublishFailure.SignInRequired,
                    "The sign-in to Beutl has ended.",
                    ex
                );
            }

            if (app.AuthenticatedUser.Value is { } current)
                return current;
        }

        throw new PackagePublishException(PackagePublishFailure.SignInRequired, "Nobody is signed in to Beutl.");
    }

    // The error the Store answered with, or null when its body cannot be read: such an error is told by its status alone.
    internal static async Task<ApiErrorResponse?> ReadErrorAsync(ApiException exception)
    {
        try
        {
            return await exception.GetContentAsAsync<ApiErrorResponse>().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static async Task<PackagePublishException> TranslateAsync(ApiException exception, PackageToPublish package)
    {
        ApiErrorCode code = (await ReadErrorAsync(exception).ConfigureAwait(false))?.ErrorCode ?? ApiErrorCode.Unknown;
        return code switch
        {
            ApiErrorCode.AuthenticationIsRequired => new PackagePublishException(
                PackagePublishFailure.SignInRequired,
                "The Store did not accept the sign-in.",
                exception
            ),
            ApiErrorCode.PackageNotFound => NotFound(package),
            ApiErrorCode.DoNotHavePermissions => NotOwner(package),
            ApiErrorCode.ReleaseVersionAlreadyExists => VersionExists(package),
            ApiErrorCode.FileIsTooLarge => TooLarge(),
            ApiErrorCode.StorageQuotaExceeded => new PackagePublishException(
                PackagePublishFailure.QuotaExceeded,
                "The account's storage is full.",
                exception
            ),
            ApiErrorCode.InvalidPackageFile => new PackagePublishException(
                PackagePublishFailure.InvalidPackage,
                "The Store could not read the package.",
                exception
            ),
            _ => new PackagePublishException(
                PackagePublishFailure.Failed,
                $"The Store refused the release ({(int)exception.StatusCode}).",
                exception
            ),
        };
    }

    private static PackagePublishException TooLarge() =>
        new(PackagePublishFailure.TooLarge, $"The archive is larger than {MaxBytes / (1024 * 1024)} MiB.");

    private static PackagePublishException NotFound(PackageToPublish package) =>
        new(PackagePublishFailure.PackageNotFound, $"The Beutl Store has no project '{package.Id}'.");

    private static PackagePublishException NotOwner(PackageToPublish package) =>
        new(PackagePublishFailure.NotOwner, $"The project '{package.Id}' belongs to another account.");

    private static PackagePublishException VersionExists(PackageToPublish package) =>
        new(PackagePublishFailure.VersionExists, $"'{package.Id}' already has a release {package.Version}.");
}
