using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using NuGet.Packaging;
using Refit;

namespace Beutl.Api.Services;

// A release read from a .nupkg. It keeps the archive, so that what the user approves is what is sent, even when the
// file changes in between.
internal sealed class PackageToPublish(byte[] archive, LocalPackage package)
{
    public byte[] Archive { get; } = archive;

    public string Id => package.Name;

    public string Version => package.Version;

    // The release's title and notes in the Store come from the nuspec's title and release notes.
    public string? Title => string.IsNullOrWhiteSpace(package.DisplayName) ? null : package.DisplayName;

    public string? ReleaseNotes => string.IsNullOrWhiteSpace(package.Description) ? null : package.Description;

    public string? TargetVersion => package.TargetVersion;
}

internal enum PackagePublishFailure
{
    SignInRequired,
    AccountChanged,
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
// (b-editor/beutl#5388). The Store adds releases only to projects that already exist.
internal static class PackagePublisher
{
    // The Store's limit for one archive.
    internal const long MaxBytes = 90L * 1024 * 1024;

    internal static string DashboardUrl(string packageId)
        => $"{BeutlApiApplication.BaseUrl}/dashboard/developer/projects/{Uri.EscapeDataString(packageId)}";

    internal static string NewProjectUrl => $"{BeutlApiApplication.BaseUrl}/dashboard/developer/new/project";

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
                .. zip.Entries.Where(entry => !entry.FullName.Contains('/') && !entry.FullName.Contains('\\')
                                              && entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
            ];
            if (manifests.Length != 1)
            {
                throw new PackagePublishException(PackagePublishFailure.InvalidPackage,
                    $"'{path}' must hold one .nuspec at its root.");
            }

            using Stream manifest = manifests[0].Open();
            package = new LocalPackage(new NuspecReader(manifest));
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or PackagePublishException))
        {
            throw new PackagePublishException(PackagePublishFailure.InvalidPackage, $"'{path}' is not a NuGet package.", ex);
        }

        if (string.IsNullOrEmpty(package.Name) || string.IsNullOrEmpty(package.Version))
            throw new PackagePublishException(PackagePublishFailure.InvalidPackage, $"'{path}' has no package ID or version.");
        return new PackageToPublish(archive, package);
    }

    // Asks the Store whether the user can add this release, so that nobody approves a release the Store would refuse.
    // The Store checks again when it is sent.
    internal static async Task<AuthenticatedUser> CheckAsync(BeutlApiApplication app, PackageToPublish package,
        CancellationToken cancellationToken)
    {
        AuthenticatedUser user = await RequireUserAsync(app, cancellationToken).ConfigureAwait(false);
        PackageResponse project;
        try
        {
            project = await app.Packages.GetPackage(package.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw NotFound(package);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            // The hidden project of another user.
            throw NotOwner(package);
        }

        if (!StringComparer.Ordinal.Equals(project.Owner.Id, user.Profile.Id))
            throw NotOwner(package);

        bool exists;
        try
        {
            await app.Releases.GetRelease(project.Name, package.Version, cancellationToken).ConfigureAwait(false);
            exists = true;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            exists = false;
        }

        if (exists)
            throw VersionExists(package);
        return user;
    }

    // Sends the release as approved, which is as the user CheckAsync returned: not as an account signed in meanwhile.
    internal static async Task PublishAsync(BeutlApiApplication app, PackageToPublish package, AuthenticatedUser approved,
        CancellationToken cancellationToken)
    {
        AuthenticatedUser user = await RequireUserAsync(app, cancellationToken).ConfigureAwait(false);
        if (!StringComparer.Ordinal.Equals(user.Profile.Id, approved.Profile.Id))
        {
            throw new PackagePublishException(PackagePublishFailure.AccountChanged,
                "Another account signed in to Beutl while the user was asked.");
        }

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

    private static async Task<AuthenticatedUser> RequireUserAsync(BeutlApiApplication app, CancellationToken cancellationToken)
    {
        if (app.AuthenticatedUser.Value is { } user)
        {
            try
            {
                await user.RefreshAsync(cancellationToken).ConfigureAwait(false);
            }
            // A refresh the server rejects ends the sign-in, and a session that ended meanwhile is gone too.
            catch (Exception ex) when (ex is AuthenticationRequiredException
                                       || (ex is ApiException && app.AuthenticatedUser.Value is null))
            {
                throw new PackagePublishException(PackagePublishFailure.SignInRequired, "The sign-in to Beutl has ended.", ex);
            }

            if (app.AuthenticatedUser.Value is { } current)
                return current;
        }

        throw new PackagePublishException(PackagePublishFailure.SignInRequired, "Nobody is signed in to Beutl.");
    }

    private static async Task<PackagePublishException> TranslateAsync(ApiException exception, PackageToPublish package)
    {
        ApiErrorCode code = ApiErrorCode.Unknown;
        try
        {
            code = (await exception.GetContentAsAsync<ApiErrorResponse>().ConfigureAwait(false))?.ErrorCode
                   ?? ApiErrorCode.Unknown;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An error that cannot be read is told by its status alone.
        }

        return code switch
        {
            ApiErrorCode.AuthenticationIsRequired => new PackagePublishException(PackagePublishFailure.SignInRequired,
                "The Store did not accept the sign-in.", exception),
            ApiErrorCode.PackageNotFound => NotFound(package),
            ApiErrorCode.DoNotHavePermissions => NotOwner(package),
            ApiErrorCode.ReleaseVersionAlreadyExists => VersionExists(package),
            ApiErrorCode.FileIsTooLarge => TooLarge(),
            ApiErrorCode.StorageQuotaExceeded => new PackagePublishException(PackagePublishFailure.QuotaExceeded,
                "The account's storage is full.", exception),
            ApiErrorCode.InvalidPackageFile => new PackagePublishException(PackagePublishFailure.InvalidPackage,
                "The Store could not read the package.", exception),
            _ => new PackagePublishException(PackagePublishFailure.Failed,
                $"The Store refused the release ({(int)exception.StatusCode}).", exception),
        };
    }

    private static PackagePublishException TooLarge()
        => new(PackagePublishFailure.TooLarge, $"The archive is larger than {MaxBytes / (1024 * 1024)} MiB.");

    private static PackagePublishException NotFound(PackageToPublish package)
        => new(PackagePublishFailure.PackageNotFound, $"The Beutl Store has no project '{package.Id}'.");

    private static PackagePublishException NotOwner(PackageToPublish package)
        => new(PackagePublishFailure.NotOwner, $"The project '{package.Id}' belongs to another account.");

    private static PackagePublishException VersionExists(PackageToPublish package)
        => new(PackagePublishFailure.VersionExists, $"'{package.Id}' already has a release {package.Version}.");
}
