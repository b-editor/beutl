namespace Beutl.Api.Clients;

public enum ApiErrorCode
{
    Unknown,

    AuthenticationIsRequired,

    DoNotHavePermissions,

    PackageNotFound,

    PackageNotFoundById,

    PackageIsPrivate,

    UserNotFound,

    UserNotFoundById,

    InvalidPackageName,

    InvalidAssetName,

    InvalidLocaleId,

    InvalidReleaseVersion,

    InvalidRefreshToken,

    InvalidRequestBody,

    AssetMustHaveAtLeastOneHashValue,

    InvalidVersionFormat,

    PackageResourceNotFound,

    PackageResouceHasAlreadyBeenAdded,

    ReleaseNotFound,

    ReleaseNotFoundById,

    CannotPublishAReleaseThatDoesNotHaveAnAsset,

    ReleaseResourceNotFound,

    ReleaseResourceHasAlreadyBeenAdded,

    AssetNotFound,

    AssetNotFoundById,

    RawAssetNotFound,

    NoFilesDataInTheRequest,

    FileIsTooLarge,

    VirtualAssetCannotBeDownloaded,

    CannotDeleteReleaseAssets,

    AiPlanRequired,

    AiUsageLimitExceeded,

    AiProviderError,

    AiJobNotFound,

    AiJobIsActive,

    AiJobLimitReached,

    AiRequestInProgress,

    AiRequestWasDeleted,

    /// <summary>The name this request was sent under belongs to a different request.</summary>
    AiRequestChanged,

    AiModelDoesNotSupportRequest,

    AiModelUnavailable,

    AiResultUnavailable,

    /// <summary>A settings sync document changed since the revision a write was based on.</summary>
    SettingsSyncConflict,

    SettingsSyncDocumentNotFound,

    SettingsSyncDocumentTooLarge,

    SettingsSyncDocumentLimitReached,

    /// <summary>A published archive is not a package the Store can read.</summary>
    InvalidPackageFile,

    ReleaseVersionAlreadyExists,

    StorageQuotaExceeded,

    /// <summary>Another package has the name, or it was published before and stays reserved.</summary>
    PackageNameUnavailable,

    /// <summary>An uploaded image is not a PNG, JPEG, GIF or WebP file.</summary>
    InvalidImageFile,
}
