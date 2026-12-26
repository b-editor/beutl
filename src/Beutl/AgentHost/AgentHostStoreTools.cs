using System.ComponentModel;
using System.Net;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using NuGet.Versioning;

namespace Beutl.AgentHost;

// Lets an agent manage the signed-in user's Beutl Store projects as the developer dashboard does (b-editor/beutl#5496).
// Nothing asks the user first: the user decided so on 2026-12-10, and each change shows a notification instead.
[McpServerToolType]
internal sealed class AgentHostStoreTools(EditorService editor)
{
    internal const string PackageIdRule =
        "A Store package ID has 3 to 50 characters: letters, digits and underscores, "
        + "in parts separated by '.', '-' or '_'.";

    private static readonly ILogger s_logger = Log.CreateLogger<AgentHostStoreTools>();
    private static readonly string[] s_packageTypes = ["extension", "material", "template", "both"];

    public sealed record ProjectSummary(
        string PackageId,
        string Kind,
        bool Public,
        string DisplayName,
        string? IconUrl,
        string? LatestVersion,
        long Downloads
    );

    public sealed record ProjectListResponse(IReadOnlyList<ProjectSummary> Projects);

    public sealed record Screenshot(string Id, string Url);

    // A language's listing text, as given and as read. "" removes that language's text.
    public sealed record ProjectTranslation(
        string Lang,
        string? DisplayName = null,
        string? ShortDescription = null,
        string? Description = null
    );

    public sealed record ReleaseTranslation(string Lang, string? ReleaseNotes = null);

    public sealed record ProjectRelease(
        string Version,
        string Title,
        string ReleaseNotes,
        string TargetVersion,
        bool Public,
        bool HasFile,
        long Downloads,
        IReadOnlyList<ReleaseTranslation> Translations
    );

    // Missing lists the parts of a store project's listing that are still empty.
    public sealed record ProjectResponse(
        string PackageId,
        string Kind,
        bool Public,
        string DisplayName,
        string ShortDescription,
        string Description,
        string PackageType,
        IReadOnlyList<string> Tags,
        string? IconUrl,
        IReadOnlyList<Screenshot> Screenshots,
        IReadOnlyList<ProjectTranslation> Translations,
        IReadOnlyList<ProjectRelease> Releases,
        string DashboardUrl,
        string StoreUrl,
        IReadOnlyList<string> Missing
    );

    public sealed record UpdateReleaseResponse(string PackageId, ProjectRelease Release);

    public sealed record DeleteReleaseResponse(string PackageId, string Version, string Status);

    public sealed record DeleteProjectResponse(string PackageId, string Status);

    [McpServerTool(Name = "list_store_projects", ReadOnly = true, OpenWorld = true)]
    [Description(
        "Lists the Beutl Store projects of the user signed in to Beutl, hidden ones included, as the developer dashboard shows them. "
            + "Each has its packageId, kind (store: an extension, material or template, which the Store lists while it is public; library: a package for extension developers), "
            + "whether it is public, display name, icon URL, latest version and downloads. read_store_project shows one in full. "
            + "Errors: sign_in_required, store_request_failed."
    )]
    public Task<ToolResult<ProjectListResponse>> ListStoreProjects(CancellationToken cancellationToken = default) =>
        RunAsync(
            async (app, token) =>
            {
                DeveloperPackageSummaryResponse[] projects = await StoreProjects
                    .ListAsync(app, token)
                    .ConfigureAwait(false);
                return new ProjectListResponse([
                    .. projects.Select(project => new ProjectSummary(
                        project.Name,
                        Kind(project.Audience),
                        project.Published,
                        project.DisplayName,
                        project.IconUrl,
                        project.LatestVersion,
                        project.Downloads
                    )),
                ]);
            },
            cancellationToken
        );

    [McpServerTool(Name = "read_store_project", ReadOnly = true, OpenWorld = true)]
    [Description(
        "Reads one of the signed-in user's Beutl Store projects as its owner sees it, hidden parts included: whether it is public, "
            + "the listing text with its translations in the Store's languages, tags, package type, icon, the screenshots with the ids update_store_project takes, "
            + "and every release with whether it is public and has a file. missing lists what the listing of a store project still lacks "
            + "among displayName, shortDescription, description, icon and screenshots. "
            + "Errors: sign_in_required, store_project_not_found, store_project_not_owned, store_request_failed."
    )]
    public Task<ToolResult<ProjectResponse>> ReadStoreProject(
        [Description("Package ID of one of the user's projects, as list_store_projects returns it.")] string packageId,
        CancellationToken cancellationToken = default
    ) =>
        RunAsync(
            async (app, token) =>
            {
                RequirePackageId(packageId);
                return ToProject(await StoreProjects.GetAsync(app, packageId, token).ConfigureAwait(false));
            },
            cancellationToken
        );

    [McpServerTool(Name = "update_store_project", Destructive = false, OpenWorld = true)]
    [Description(
        "Changes the Store listing of one of the signed-in user's Beutl Store projects, and shows or hides the project in the Store. "
            + "Pass only what should change, at least one. A project publish_extension created stays hidden until public is true: "
            + "fill its listing first (read_store_project reports what is missing; render screenshots with render_still), and make it public when the user wants it listed. "
            + "public is applied last, once every other change succeeded. "
            + "screenshots is the full list the project keeps, in order: an id from read_store_project keeps that screenshot, an absolute image path uploads a new one, "
            + "and a screenshot left out is deleted. Images are PNG, JPEG, GIF or WebP files of at most 10 MiB. "
            + "Returns the project as read_store_project does. Errors: sign_in_required, store_project_not_found, store_project_not_owned, screenshot_not_found, "
            + "invalid_value (target names the parameter), invalid_image, image_too_large, storage_quota_exceeded, store_request_failed. "
            + "When some changes were saved before a failure, its hint says so; read_store_project then shows the project as it is."
    )]
    public async Task<ToolResult<ProjectResponse>> UpdateStoreProject(
        [Description("Package ID of one of the user's projects, as list_store_projects returns it.")] string packageId,
        [Description("Name shown in the Store, at most 50 characters.")] string? displayName = null,
        [Description("Summary shown in Store lists, at most 200 characters.")] string? shortDescription = null,
        [Description("Description shown on the project's Store page, at most 1000 characters.")]
            string? description = null,
        [Description("Tags shown in the Store. Replaces all of them; [] removes them.")] string[]? tags = null,
        [Description("What the project holds: extension, material, template or both. Store projects only.")]
            string? packageType = null,
        [Description("true lists the project in the Store; false hides it.")] bool? @public = null,
        [Description("Absolute path to the icon image.")] string? icon = null,
        [Description(
            "Every screenshot the project keeps, in order: the id of a screenshot it has, or an absolute path to an image to upload. [] deletes them all."
        )]
            string[]? screenshots = null,
        [Description(
            "Listing text per language: [{\"lang\": a language code the Store supports, such as \"ja\", \"en\" or \"zh-CN\", "
                + "\"displayName\", \"shortDescription\", \"description\"}]. The Store rejects a language it does not support. "
                + "A field left out stays as it is; \"\" removes that language's text, so the Store shows the original instead."
        )]
            ProjectTranslation[]? translations = null,
        CancellationToken cancellationToken = default
    )
    {
        bool listingChanged = false;
        bool? madePublic = null;
        // The parameter being applied, which an error names when the Store does not name a field.
        string? step = null;
        try
        {
            RequirePackageId(packageId);
            bool text =
                displayName is not null
                || shortDescription is not null
                || description is not null
                || tags is not null
                || packageType is not null
                || translations is not null;
            if (!text && @public is null && icon is null && screenshots is null)
                throw InvalidValue("Pass at least one change.", null);
            if (packageType is not null && !s_packageTypes.Contains(packageType))
                throw InvalidValue("packageType must be extension, material, template or both.", "packageType");
            if (translations is not null)
                RequireUniqueLanguages(translations.Select(translation => translation?.Lang));
            if (icon is not null && !Path.IsPathFullyQualified(icon))
                throw InvalidValue("Provide an absolute path to the icon image.", "icon");
            if (screenshots?.Any(string.IsNullOrWhiteSpace) == true)
                throw InvalidValue("A screenshot is neither an id nor a path.", "screenshots");

            BeutlApiApplication app = RequireApplication();
            using CancellationTokenSource lifetime = app.CreateLifetimeLinkedTokenSource(cancellationToken);
            CancellationToken token = lifetime.Token;

            // Every image is read and checked before anything is sent, so that a file the Store would refuse changes
            // nothing.
            step = "icon";
            StoreImage? iconImage = icon is null
                ? null
                : await StoreProjects.ReadImageAsync(icon, token).ConfigureAwait(false);
            step = "screenshots";
            var uploads = new StoreImage?[screenshots?.Length ?? 0];
            for (int i = 0; i < uploads.Length; i++)
            {
                if (Path.IsPathFullyQualified(screenshots![i]))
                    uploads[i] = await StoreProjects.ReadImageAsync(screenshots[i], token).ConfigureAwait(false);
            }

            string[] current = [];
            if (screenshots is not null)
            {
                DeveloperPackageResponse project = await StoreProjects
                    .GetAsync(app, packageId, token)
                    .ConfigureAwait(false);
                current = [.. project.Screenshots.Select(screenshot => screenshot.Id)];
                RequireKnownScreenshots(screenshots, uploads, current);
            }

            DeveloperPackageResponse? latest = null;
            if (text)
            {
                step = null;
                latest = await StoreProjects
                    .UpdateAsync(
                        app,
                        packageId,
                        new UpdateDeveloperPackageRequest
                        {
                            DisplayName = displayName,
                            ShortDescription = shortDescription,
                            Description = description,
                            Tags = tags,
                            PackageType = packageType,
                            Translations = translations
                                ?.Select(translation => new DeveloperPackageTranslationRequest
                                {
                                    Lang = translation.Lang,
                                    DisplayName = translation.DisplayName,
                                    ShortDescription = translation.ShortDescription,
                                    Description = translation.Description,
                                })
                                .ToArray(),
                        },
                        token
                    )
                    .ConfigureAwait(false);
                listingChanged = true;
            }

            if (iconImage is not null)
            {
                step = "icon";
                await StoreProjects.SetIconAsync(app, packageId, iconImage, token).ConfigureAwait(false);
                listingChanged = true;
                latest = null;
            }

            if (screenshots is not null)
            {
                step = "screenshots";
                // Uploads first, in the order given; the Store adds each one last.
                string[] wanted = new string[screenshots.Length];
                var added = new List<string>();
                for (int i = 0; i < screenshots.Length; i++)
                {
                    if (uploads[i] is { } image)
                    {
                        DeveloperScreenshotResponse screenshot = await StoreProjects
                            .AddScreenshotAsync(app, packageId, image, token)
                            .ConfigureAwait(false);
                        listingChanged = true;
                        latest = null;
                        wanted[i] = screenshot.Id;
                        added.Add(screenshot.Id);
                    }
                    else
                    {
                        wanted[i] = screenshots[i];
                    }
                }

                var kept = wanted.ToHashSet(StringComparer.Ordinal);
                foreach (string id in current.Where(id => !kept.Contains(id)))
                {
                    await StoreProjects.DeleteScreenshotAsync(app, packageId, id, token).ConfigureAwait(false);
                    listingChanged = true;
                    latest = null;
                }

                // What is left keeps its order, followed by the uploads.
                string[] order = [.. current.Where(kept.Contains), .. added];
                if (!order.SequenceEqual(wanted, StringComparer.Ordinal))
                {
                    await StoreProjects.ReorderScreenshotsAsync(app, packageId, wanted, token).ConfigureAwait(false);
                    listingChanged = true;
                    latest = null;
                }
            }

            // Last, so that a project goes public only with the listing it was meant to have.
            if (@public is { } visible)
            {
                step = "public";
                latest = await StoreProjects
                    .UpdateAsync(app, packageId, new UpdateDeveloperPackageRequest { Published = visible }, token)
                    .ConfigureAwait(false);
                madePublic = visible;
            }

            step = null;
            latest ??= await StoreProjects.GetAsync(app, packageId, token).ConfigureAwait(false);
            return ToolResult<ProjectResponse>.Success(ToProject(latest));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ToolError error = ToToolError(ex, step, release: false, cancellationToken);
            return new ToolResult<ProjectResponse>(null, listingChanged ? AfterPartialChange(error) : error);
        }
        finally
        {
            // What the Store accepted is told even when a later step failed.
            var lines = new List<string>();
            if (listingChanged)
                lines.Add(string.Format(ExtensionsStrings.StoreProject_ListingUpdated, packageId));
            if (madePublic is { } shown)
                lines.Add(
                    string.Format(
                        shown ? ExtensionsStrings.StoreProject_MadePublic : ExtensionsStrings.StoreProject_MadeHidden,
                        packageId
                    )
                );
            if (lines.Count != 0)
                Notify(
                    editor,
                    ExtensionsStrings.StoreProject_Title,
                    string.Join(Environment.NewLine, lines),
                    packageId
                );
        }
    }

    [McpServerTool(Name = "update_store_release", Destructive = false, OpenWorld = true)]
    [Description(
        "Changes a release of one of the signed-in user's Beutl Store projects: its title, its release notes and their translations in the Store's languages, "
            + "the Beutl versions it targets, and whether it is public. Pass only what should change, at least one. "
            + "A public release is listed in the Store only while its project is public too. Returns the release. "
            + "Errors: sign_in_required, store_project_not_found, store_project_not_owned, release_not_found, "
            + "release_has_no_file (a release without a file cannot be made public), invalid_value, store_request_failed."
    )]
    public Task<ToolResult<UpdateReleaseResponse>> UpdateStoreRelease(
        [Description("Package ID of one of the user's projects, as list_store_projects returns it.")] string packageId,
        [Description("Version of the release, as read_store_project lists it.")] string version,
        [Description("Release title, at most 50 characters.")] string? title = null,
        [Description("Release notes, at most 1000 characters.")] string? releaseNotes = null,
        [Description(
            "Beutl versions the release supports: a version or a NuGet version range. A store project's release keeps one."
        )]
            string? targetVersion = null,
        [Description("true makes the release public; false hides it.")] bool? @public = null,
        [Description(
            "Release notes per language: [{\"lang\": a language code the Store supports, such as \"ja\", \"en\" or \"zh-CN\", \"releaseNotes\"}]. "
                + "The Store rejects a language it does not support. "
                + "\"\" removes that language's notes, so the Store shows releaseNotes instead."
        )]
            ReleaseTranslation[]? translations = null,
        CancellationToken cancellationToken = default
    ) =>
        RunAsync(
            async (app, token) =>
            {
                RequirePackageId(packageId);
                string normalized = RequireVersion(version);
                if (
                    title is null
                    && releaseNotes is null
                    && targetVersion is null
                    && @public is null
                    && translations is null
                )
                    throw InvalidValue("Pass at least one change.", null);
                if (translations is not null)
                    RequireUniqueLanguages(translations.Select(translation => translation?.Lang));

                DeveloperReleaseResponse release = await StoreProjects
                    .UpdateReleaseAsync(
                        app,
                        packageId,
                        normalized,
                        new UpdateDeveloperReleaseRequest
                        {
                            Title = title,
                            Description = releaseNotes,
                            TargetVersion = targetVersion,
                            Published = @public,
                            Translations = translations
                                ?.Select(translation => new DeveloperReleaseTranslationRequest
                                {
                                    Lang = translation.Lang,
                                    Description = translation.ReleaseNotes,
                                })
                                .ToArray(),
                        },
                        token
                    )
                    .ConfigureAwait(false);
                Notify(
                    editor,
                    ExtensionsStrings.StoreProject_Title,
                    string.Format(ExtensionsStrings.StoreProject_ReleaseUpdated, packageId, release.Version),
                    packageId
                );
                return new UpdateReleaseResponse(packageId, ToRelease(release));
            },
            cancellationToken,
            release: true
        );

    [McpServerTool(Name = "delete_store_release", Destructive = true, OpenWorld = true)]
    [Description(
        "Deletes a release from one of the signed-in user's Beutl Store projects, with its file. It cannot be undone, "
            + "and the deleted version cannot be published to the project again: publish a higher version instead. "
            + "Errors: sign_in_required, store_project_not_found, store_project_not_owned, release_not_found, store_request_failed."
    )]
    public Task<ToolResult<DeleteReleaseResponse>> DeleteStoreRelease(
        [Description("Package ID of one of the user's projects, as list_store_projects returns it.")] string packageId,
        [Description("Version of the release, as read_store_project lists it.")] string version,
        CancellationToken cancellationToken = default
    ) =>
        RunAsync(
            async (app, token) =>
            {
                RequirePackageId(packageId);
                string normalized = RequireVersion(version);
                await StoreProjects.DeleteReleaseAsync(app, packageId, normalized, token).ConfigureAwait(false);
                Notify(
                    editor,
                    ExtensionsStrings.StoreProject_Title,
                    string.Format(ExtensionsStrings.StoreProject_ReleaseDeleted, packageId, normalized),
                    packageId
                );
                return new DeleteReleaseResponse(packageId, normalized, "deleted");
            },
            cancellationToken,
            release: true
        );

    [McpServerTool(Name = "delete_store_project", Destructive = true, OpenWorld = true)]
    [Description(
        "Deletes one of the signed-in user's Beutl Store projects: the whole project, every release and its listing. It cannot be undone. "
            + "A package ID that was ever published stays reserved, so a project with it cannot be created again, by publish_extension either. "
            + "Errors: sign_in_required, store_project_not_found, store_project_not_owned, store_request_failed."
    )]
    public Task<ToolResult<DeleteProjectResponse>> DeleteStoreProject(
        [Description("Package ID of one of the user's projects, as list_store_projects returns it.")] string packageId,
        CancellationToken cancellationToken = default
    ) =>
        RunAsync(
            async (app, token) =>
            {
                RequirePackageId(packageId);
                await StoreProjects.DeleteAsync(app, packageId, token).ConfigureAwait(false);
                // The project's dashboard page is gone, so the notification links nowhere.
                Notify(
                    editor,
                    ExtensionsStrings.StoreProject_Title,
                    string.Format(ExtensionsStrings.StoreProject_Deleted, packageId),
                    dashboardPackageId: null
                );
                return new DeleteProjectResponse(packageId, "deleted");
            },
            cancellationToken
        );

    internal static ProjectResponse ToProject(DeveloperPackageResponse project)
    {
        bool store = IsStore(project.Audience);
        return new ProjectResponse(
            project.Name,
            Kind(project.Audience),
            project.Published,
            project.DisplayName,
            project.ShortDescription,
            project.Description,
            project.PackageType,
            project.Tags,
            project.IconUrl,
            [.. project.Screenshots.Select(screenshot => new Screenshot(screenshot.Id, screenshot.Url))],
            [
                .. project.Translations.Select(translation => new ProjectTranslation(
                    translation.Lang,
                    translation.DisplayName,
                    translation.ShortDescription,
                    translation.Description
                )),
            ],
            [.. project.Releases.Select(ToRelease)],
            PackagePublisher.DashboardUrl(project.Name),
            StoreProjects.StoreUrl(project.Name),
            store ? Missing(project) : []
        );
    }

    internal static ToolError ToError(StoreProjectException exception, string? step = null, bool release = false) =>
        exception.Failure switch
        {
            StoreProjectFailure.SignInRequired => new ToolError(
                "sign_in_required",
                exception.Message,
                Hint: "Ask the user to sign in to Beutl, then call this again."
            ),
            StoreProjectFailure.ProjectNotFound => new ToolError(
                "store_project_not_found",
                exception.Message,
                "packageId",
                "list_store_projects lists the user's projects."
            ),
            StoreProjectFailure.NotOwner => new ToolError(
                "store_project_not_owned",
                exception.Message,
                "packageId",
                "Use the package ID of one of the user's own projects."
            ),
            StoreProjectFailure.ReleaseNotFound => new ToolError(
                "release_not_found",
                exception.Message,
                "version",
                "read_store_project lists the project's releases."
            ),
            StoreProjectFailure.ScreenshotNotFound => new ToolError(
                "screenshot_not_found",
                exception.Message,
                "screenshots",
                "read_store_project lists the project's screenshots."
            ),
            StoreProjectFailure.InvalidValue => new ToolError(
                "invalid_value",
                exception.Message,
                ToParameter(exception.Field, release) ?? step
            ),
            StoreProjectFailure.InvalidPackageName => new ToolError(
                "invalid_package_id",
                exception.Message,
                Hint: PackageIdRule
            ),
            StoreProjectFailure.PackageNameUnavailable => new ToolError(
                "package_id_unavailable",
                exception.Message,
                Hint: "Use another package ID."
            ),
            StoreProjectFailure.InvalidImage => new ToolError(
                "invalid_image",
                exception.Message,
                step,
                "Use a PNG, JPEG, GIF or WebP image."
            ),
            StoreProjectFailure.ImageTooLarge => new ToolError(
                "image_too_large",
                exception.Message,
                step,
                $"Use an image of at most {StoreProjects.MaxImageBytes / (1024 * 1024)} MiB."
            ),
            StoreProjectFailure.QuotaExceeded => new ToolError("storage_quota_exceeded", exception.Message, step),
            StoreProjectFailure.ReleaseHasNoFile => new ToolError(
                "release_has_no_file",
                exception.Message,
                "public",
                "Only a release published with its file can be made public; publish_extension publishes a new version."
            ),
            StoreProjectFailure.Failed when StoreRequestFailure.StatusCode(exception) is { } status =>
                FormatStoreProjectFailure(exception, status, step),
            _ => new ToolError("store_request_failed", exception.Message, step),
        };

    private static ToolError FormatStoreProjectFailure(
        StoreProjectException exception,
        HttpStatusCode status,
        string? step
    )
    {
        s_logger.LogWarning(exception, "A Beutl Store request failed.");
        string prefix = $"The Store refused the request ({(int)status}): ";
        string message = exception.Message.StartsWith(prefix, StringComparison.Ordinal)
            ? $"The Beutl Store answered with an error ({(int)status}): {exception.Message[prefix.Length..]}"
            : $"The Beutl Store answered with an error ({(int)status}).";
        return new ToolError("store_request_failed", message, step, StoreRequestFailure.RetryHint);
    }

    // Tells the user what an agent changed in the Store, without stopping either of them.
    internal static void Notify(EditorService editor, string title, string message, string? dashboardPackageId)
    {
        if (editor.AppServices.GetService(typeof(INotificationService)) is not INotificationService notifications)
            return;

        NotificationAction[]? actions = dashboardPackageId is null
            ? null
            :
            [
                new NotificationAction(ExtensionsStrings.StoreProject_OpenDashboard, () =>
                    AppUpdateController.OpenUrl(notifications, PackagePublisher.DashboardUrl(dashboardPackageId))
                ),
            ];
        notifications.ShowSuccess(title, message, actions: actions);
    }

    // The hint of an error that came after the Store accepted some changes.
    internal static ToolError AfterPartialChange(
        ToolError error,
        string saved = "Some changes were saved before this failed"
    ) =>
        error with
        {
            Hint =
                $"{saved}; read_store_project shows the project as it is now."
                + (error.Hint is null ? "" : " " + error.Hint),
        };

    private async Task<ToolResult<T>> RunAsync<T>(
        Func<BeutlApiApplication, CancellationToken, Task<T>> run,
        CancellationToken cancellationToken,
        bool release = false
    )
    {
        try
        {
            BeutlApiApplication app = RequireApplication();
            using CancellationTokenSource lifetime = app.CreateLifetimeLinkedTokenSource(cancellationToken);
            return ToolResult<T>.Success(await run(app, lifetime.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ToolResult<T>(default, ToToolError(ex, step: null, release, cancellationToken));
        }
    }

    private static ToolError ToToolError(
        Exception exception,
        string? step,
        bool release,
        CancellationToken cancellationToken
    )
    {
        if (exception is ReconcileException reconcile)
            return reconcile.Error;
        if (exception is StoreProjectException store)
            return ToError(store, step, release);
        if (StoreRequestFailure.IsStoreRequestFailure(exception, cancellationToken))
            return StoreRequestFailure.ToToolError(exception, step, StoreRequestFailure.RetryHint);

        s_logger.LogWarning(exception, "A Beutl Store request failed.");
        return new ToolError(
            "store_request_failed",
            $"The Store request failed ({exception.GetType().Name}).",
            step,
            "See the Beutl log for details."
        );
    }

    // The tool parameter a field of the Store's request stands for. Two have other names here.
    private static string? ToParameter(string? field, bool release) =>
        field switch
        {
            "published" => "public",
            "description" when release => "releaseNotes",
            "ids" => "screenshots",
            _ => field,
        };

    private static ProjectRelease ToRelease(DeveloperReleaseResponse release) =>
        new(
            release.Version,
            release.Title,
            release.Description,
            release.TargetVersion,
            release.Published,
            release.HasFile,
            release.Downloads,
            [
                .. release.Translations.Select(translation => new ReleaseTranslation(
                    translation.Lang,
                    translation.Description
                )),
            ]
        );

    private static bool IsStore(string audience) =>
        StringComparer.OrdinalIgnoreCase.Equals(audience, StoreProjects.StoreAudience);

    private static string Kind(string audience) => IsStore(audience) ? "store" : "library";

    private static string[] Missing(DeveloperPackageResponse project)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(project.DisplayName))
            missing.Add("displayName");
        if (string.IsNullOrWhiteSpace(project.ShortDescription))
            missing.Add("shortDescription");
        if (string.IsNullOrWhiteSpace(project.Description))
            missing.Add("description");
        if (string.IsNullOrEmpty(project.IconUrl))
            missing.Add("icon");
        if (project.Screenshots.Length == 0)
            missing.Add("screenshots");
        return [.. missing];
    }

    // Each entry that is not a path must be a screenshot the project has, once, so that the reorder holds exactly its
    // screenshots.
    private static void RequireKnownScreenshots(string[] screenshots, StoreImage?[] uploads, string[] current)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < screenshots.Length; i++)
        {
            if (uploads[i] is not null)
                continue;

            string id = screenshots[i];
            if (!current.Contains(id, StringComparer.Ordinal))
            {
                throw new ReconcileException(
                    new ToolError(
                        "screenshot_not_found",
                        $"'{id}' is neither a screenshot of the project nor an absolute image path.",
                        "screenshots",
                        "read_store_project lists the project's screenshots."
                    )
                );
            }

            if (!seen.Add(id))
                throw InvalidValue($"The screenshot '{id}' is listed twice.", "screenshots");
        }
    }

    // One entry of listing text per language; the API decides which languages it accepts, so the list is not kept here.
    private static void RequireUniqueLanguages(IEnumerable<string?> languages)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? language in languages)
        {
            if (string.IsNullOrWhiteSpace(language))
                throw InvalidValue("Each translation needs a lang.", "translations");
            if (!seen.Add(language))
                throw InvalidValue($"The translation for {language} is given twice.", "translations");
        }
    }

    private static void RequirePackageId(string packageId)
    {
        if (string.IsNullOrWhiteSpace(packageId))
            throw InvalidValue("Provide the package ID of one of the user's projects.", "packageId");
    }

    // The Store finds a release by its normalized version, so 1.0 finds 1.0.0.
    private static string RequireVersion(string version) =>
        NuGetVersion.TryParse(version, out NuGetVersion? parsed)
            ? parsed.ToNormalizedString()
            : throw InvalidValue("Provide the release's version, such as 1.2.0.", "version");

    private static ReconcileException InvalidValue(string message, string? target) =>
        new(new ToolError("invalid_value", message, target));

    private BeutlApiApplication RequireApplication() =>
        editor.ApiApplication
        ?? throw new ReconcileException(
            new ToolError(ErrorCode.LiveUnavailable, "The Beutl Store is unavailable in this Beutl instance.")
        );
}
