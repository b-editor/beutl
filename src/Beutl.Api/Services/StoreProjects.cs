using System.Net;
using System.Net.Http.Headers;
using Beutl.Api.Clients;
using Refit;

namespace Beutl.Api.Services;

internal enum StoreProjectFailure
{
    SignInRequired,
    ProjectNotFound,
    NotOwner,
    ReleaseNotFound,
    ScreenshotNotFound,
    InvalidValue,
    InvalidPackageName,
    PackageNameUnavailable,
    InvalidImage,
    ImageTooLarge,
    QuotaExceeded,
    ReleaseHasNoFile,
    Failed,
}

// A failure the Store answered with, or one found before asking it. The message is the Store's when it gave one; a
// failure of no kind of its own states the HTTP status in it.
internal sealed class StoreProjectException(
    StoreProjectFailure failure,
    string message,
    string? field = null,
    Exception? inner = null
) : Exception(message, inner)
{
    public StoreProjectFailure Failure { get; } = failure;

    // The request field the Store refused, when it names one.
    public string? Field { get; } = field;
}

// An image read for the Store. It keeps the bytes, so that what was checked is what is sent, even when the file changes
// in between.
internal sealed class StoreImage(byte[] bytes, string contentType)
{
    public string ContentType { get; } = contentType;

    public HttpContent CreateContent()
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(ContentType);
        return content;
    }
}

// Manages the signed-in user's Store projects as the developer dashboard does, through the owner API
// (b-editor/beutl-web#394). Every request goes with the user's session; Beutl holds no key of its own.
internal static class StoreProjects
{
    // The audience of a project the Store lists. A DEVELOPMENT project is a library for extension developers.
    internal const string StoreAudience = "USER";

    // The Store's limit for one image.
    internal const long MaxImageBytes = 10L * 1024 * 1024;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];

    internal static string StoreUrl(string packageId) =>
        $"{BeutlApiApplication.BaseUrl}/store/{Uri.EscapeDataString(packageId)}";

    internal static Task<DeveloperPackageSummaryResponse[]> ListAsync(
        BeutlApiApplication app,
        CancellationToken cancellationToken
    ) => SendAsync(app, client => client.GetPackages(cancellationToken), cancellationToken);

    internal static Task<DeveloperPackageResponse> GetAsync(
        BeutlApiApplication app,
        string packageId,
        CancellationToken cancellationToken
    ) => SendAsync(app, client => client.GetPackage(packageId, cancellationToken), cancellationToken);

    // Creates a Store project, which stays hidden until it is made public.
    internal static Task<DeveloperPackageResponse> CreateAsync(
        BeutlApiApplication app,
        string packageId,
        CancellationToken cancellationToken
    ) =>
        SendAsync(
            app,
            client =>
                client.CreatePackage(
                    new CreateDeveloperPackageRequest { Name = packageId, Audience = StoreAudience },
                    cancellationToken
                ),
            cancellationToken
        );

    internal static Task<DeveloperPackageResponse> UpdateAsync(
        BeutlApiApplication app,
        string packageId,
        UpdateDeveloperPackageRequest request,
        CancellationToken cancellationToken
    ) => SendAsync(app, client => client.UpdatePackage(packageId, request, cancellationToken), cancellationToken);

    internal static Task DeleteAsync(BeutlApiApplication app, string packageId, CancellationToken cancellationToken) =>
        SendAsync(app, client => client.DeletePackage(packageId, cancellationToken), cancellationToken);

    internal static async Task<string> SetIconAsync(
        BeutlApiApplication app,
        string packageId,
        StoreImage image,
        CancellationToken cancellationToken
    )
    {
        using HttpContent content = image.CreateContent();
        DeveloperPackageIconResponse response = await SendAsync(
                app,
                client => client.SetIcon(packageId, content, cancellationToken),
                cancellationToken
            )
            .ConfigureAwait(false);
        return response.IconUrl;
    }

    internal static async Task<DeveloperScreenshotResponse> AddScreenshotAsync(
        BeutlApiApplication app,
        string packageId,
        StoreImage image,
        CancellationToken cancellationToken
    )
    {
        using HttpContent content = image.CreateContent();
        return await SendAsync(
                app,
                client => client.AddScreenshot(packageId, content, cancellationToken),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    internal static Task<DeveloperScreenshotsResponse> ReorderScreenshotsAsync(
        BeutlApiApplication app,
        string packageId,
        string[] ids,
        CancellationToken cancellationToken
    ) =>
        SendAsync(
            app,
            client =>
                client.ReorderScreenshots(
                    packageId,
                    new ReorderDeveloperScreenshotsRequest { Ids = ids },
                    cancellationToken
                ),
            cancellationToken
        );

    internal static Task DeleteScreenshotAsync(
        BeutlApiApplication app,
        string packageId,
        string id,
        CancellationToken cancellationToken
    ) => SendAsync(app, client => client.DeleteScreenshot(packageId, id, cancellationToken), cancellationToken);

    internal static Task<DeveloperReleaseResponse> UpdateReleaseAsync(
        BeutlApiApplication app,
        string packageId,
        string version,
        UpdateDeveloperReleaseRequest request,
        CancellationToken cancellationToken
    ) =>
        SendAsync(
            app,
            client => client.UpdateRelease(packageId, version, request, cancellationToken),
            cancellationToken
        );

    internal static Task DeleteReleaseAsync(
        BeutlApiApplication app,
        string packageId,
        string version,
        CancellationToken cancellationToken
    ) => SendAsync(app, client => client.DeleteRelease(packageId, version, cancellationToken), cancellationToken);

    // Reads an icon or a screenshot and checks it as the Store would, so that a file it refuses is refused before
    // anything is sent.
    internal static async Task<StoreImage> ReadImageAsync(string path, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                throw new StoreProjectException(StoreProjectFailure.InvalidImage, $"There is no file at '{path}'.");
            if (file.Length > MaxImageBytes)
                throw ImageTooLarge(path);

            bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new StoreProjectException(
                StoreProjectFailure.InvalidImage,
                $"'{path}' could not be read.",
                inner: ex
            );
        }

        // The file can grow after it was measured.
        if (bytes.Length > MaxImageBytes)
            throw ImageTooLarge(path);
        string contentType = DetectImageType(bytes)
            ?? throw new StoreProjectException(
                StoreProjectFailure.InvalidImage,
                $"'{path}' is not a PNG, JPEG, GIF or WebP image."
            );
        return new StoreImage(bytes, contentType);
    }

    // The type the bytes of an image have, not its file name: the Store checks the bytes too.
    internal static string? DetectImageType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(PngSignature))
            return "image/png";
        if (bytes.StartsWith(JpegSignature))
            return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8))
            return "image/gif";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        return null;
    }

    private static async Task<T> SendAsync<T>(
        BeutlApiApplication app,
        Func<IDeveloperPackagesClient, Task<T>> send,
        CancellationToken cancellationToken
    )
    {
        await RequireUserAsync(app, cancellationToken).ConfigureAwait(false);
        try
        {
            return await send(app.DeveloperPackages).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            throw await TranslateAsync(ex).ConfigureAwait(false);
        }
    }

    private static Task SendAsync(
        BeutlApiApplication app,
        Func<IDeveloperPackagesClient, Task> send,
        CancellationToken cancellationToken
    ) =>
        SendAsync(
            app,
            async client =>
            {
                await send(client).ConfigureAwait(false);
                return true;
            },
            cancellationToken
        );

    private static async Task RequireUserAsync(BeutlApiApplication app, CancellationToken cancellationToken)
    {
        try
        {
            await PackagePublisher.RequireUserAsync(app, cancellationToken).ConfigureAwait(false);
        }
        catch (PackagePublishException ex) when (ex.Failure == PackagePublishFailure.SignInRequired)
        {
            throw new StoreProjectException(StoreProjectFailure.SignInRequired, ex.Message, inner: ex);
        }
    }

    private static async Task<StoreProjectException> TranslateAsync(ApiException exception)
    {
        ApiErrorResponse? error = await PackagePublisher.ReadErrorAsync(exception).ConfigureAwait(false);
        StoreProjectFailure failure = (error?.ErrorCode ?? ApiErrorCode.Unknown) switch
        {
            ApiErrorCode.AuthenticationIsRequired => StoreProjectFailure.SignInRequired,
            ApiErrorCode.PackageNotFound => StoreProjectFailure.ProjectNotFound,
            ApiErrorCode.DoNotHavePermissions => StoreProjectFailure.NotOwner,
            ApiErrorCode.ReleaseNotFound => StoreProjectFailure.ReleaseNotFound,
            ApiErrorCode.PackageResourceNotFound => StoreProjectFailure.ScreenshotNotFound,
            ApiErrorCode.InvalidRequestBody => StoreProjectFailure.InvalidValue,
            ApiErrorCode.InvalidPackageName => StoreProjectFailure.InvalidPackageName,
            ApiErrorCode.PackageNameUnavailable => StoreProjectFailure.PackageNameUnavailable,
            ApiErrorCode.InvalidImageFile => StoreProjectFailure.InvalidImage,
            ApiErrorCode.FileIsTooLarge => StoreProjectFailure.ImageTooLarge,
            ApiErrorCode.StorageQuotaExceeded => StoreProjectFailure.QuotaExceeded,
            ApiErrorCode.CannotPublishAReleaseThatDoesNotHaveAnAsset => StoreProjectFailure.ReleaseHasNoFile,
            _ when exception.StatusCode == HttpStatusCode.Unauthorized => StoreProjectFailure.SignInRequired,
            // Told by its status alone, even a 404: a route this Store lacks must not read as a missing project.
            _ => StoreProjectFailure.Failed,
        };

        string? message = string.IsNullOrWhiteSpace(error?.Message) ? null : error.Message;
        if (failure == StoreProjectFailure.Failed)
        {
            message = message is null
                ? $"The Store refused the request ({(int)exception.StatusCode})."
                : $"The Store refused the request ({(int)exception.StatusCode}): {message}";
        }

        return new StoreProjectException(failure, message ?? DefaultMessage(failure), error?.Field, exception);
    }

    private static string DefaultMessage(StoreProjectFailure failure) =>
        failure switch
        {
            StoreProjectFailure.SignInRequired => "The Store did not accept the sign-in.",
            StoreProjectFailure.ProjectNotFound => "The Beutl Store has no project with this package ID.",
            StoreProjectFailure.NotOwner => "The project belongs to another account.",
            StoreProjectFailure.ReleaseNotFound => "The project has no release with this version.",
            StoreProjectFailure.ScreenshotNotFound => "The project has no screenshot with this ID.",
            StoreProjectFailure.InvalidValue => "The Store refused a value of the request.",
            StoreProjectFailure.InvalidPackageName => "The package ID does not follow the Store's rule.",
            StoreProjectFailure.PackageNameUnavailable => "Another project has this package ID, or it is reserved.",
            StoreProjectFailure.InvalidImage => "The Store could not read the image.",
            StoreProjectFailure.ImageTooLarge => $"The image is larger than {MaxImageBytes / (1024 * 1024)} MiB.",
            StoreProjectFailure.QuotaExceeded => "The account's storage is full.",
            StoreProjectFailure.ReleaseHasNoFile => "A release without a file cannot be made public.",
            _ => "The Store refused the request.",
        };

    private static StoreProjectException ImageTooLarge(string path) =>
        new(StoreProjectFailure.ImageTooLarge, $"'{path}' is larger than {MaxImageBytes / (1024 * 1024)} MiB.");
}
