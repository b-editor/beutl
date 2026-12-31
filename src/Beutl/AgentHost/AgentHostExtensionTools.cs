using System.ComponentModel;
using System.Net;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tools;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.Services;
using Beutl.ViewModels.ExtensionsPages;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using Refit;

namespace Beutl.AgentHost;

[McpServerToolType]
internal sealed class AgentHostExtensionTools(EditorService editor) : ToolBase
{
    private const string StoreRetryHint =
        "Try again later, or install the extension from a file with install_extension and its path.";
    private static readonly ILogger s_logger = Log.CreateLogger<AgentHostExtensionTools>();

    public sealed record SearchItem(string PackageId, string? DisplayName, string Publisher, string? Description, bool Paid, bool Owned);
    public sealed record SearchResponse(IReadOnlyList<SearchItem> Extensions);
    public sealed record InstalledItem(string PackageId, string? InstalledVersion, string? LoadedVersion,
        string? PendingInstallVersion, bool PendingUninstall, bool RestartRequired);
    // BeutlVersion is the version of this Beutl, which an extension built for it references Beutl.Extensibility.Sdk at.
    public sealed record ListResponse(string BeutlVersion, IReadOnlyList<InstalledItem> Extensions);
    public sealed record InstallResponse(string PackageId, string Version, string Status, bool Loaded, bool RestartRequired);
    // InstalledVersion serves until Beutl is started again.
    public sealed record UpdateResponse(string PackageId, string InstalledVersion, string Version, string Status, bool RestartRequired);
    public sealed record ChangeResponse(string PackageId, string? InstalledVersion, string Status, bool RestartRequired);
    public sealed record ReloadResponse(
        string Name, string BeutlVersion, string Status, bool OldBuildCollected, int ObjectsTakenOut,
        IReadOnlyList<string> ObjectsNotTakenOut, int ObjectsPutBack, IReadOnlyList<string> ObjectsNotPutBack,
        int TabsReopened, IReadOnlyList<string> TabsMissing, bool UndoHistoryCleared, string? LoadError);
    // Listed is true only while the project and this release are both public.
    public sealed record PublishResponse(string PackageId, string Version, string Status, string DashboardUrl,
        bool ProjectCreated, bool Listed, AgentHostStoreTools.ProjectResponse Project);

    [McpServerTool(Name = "search_extensions", ReadOnly = true, OpenWorld = true)]
    [Description("Searches the Beutl Store for extensions. Use a returned packageId with install_extension.")]
    public ValueTask<ToolResult<SearchResponse>> SearchExtensions(
        [Description("Search terms for the extension name or description.")] string query,
        [Description("Number of results to skip.")] int offset = 0,
        [Description("Maximum results to return, from 1 to 30.")] int limit = 20,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(query)) throw ReconcileException.Rejected("Provide a search query.", "query");
            if (offset < 0) throw ReconcileException.Rejected("Offset must be nonnegative.", "offset");
            if (limit is < 1 or > 30) throw ReconcileException.Rejected("Limit must be between 1 and 30.", "limit");

            return await LoadStoreAsync(
                (discover, token) => discover.Search(query.Trim(), token, offset, limit, PackageKindFilter.Extension),
                cancellationToken);
        });

    [McpServerTool(Name = "list_store_extensions", ReadOnly = true, OpenWorld = true)]
    [Description("Lists the extensions featured in the Beutl Store. Use offset and limit to page through the list.")]
    public ValueTask<ToolResult<SearchResponse>> ListStoreExtensions(
        [Description("Number of results to skip.")] int offset = 0,
        [Description("Maximum results to return, from 1 to 30.")] int limit = 20,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            if (offset < 0) throw ReconcileException.Rejected("Offset must be nonnegative.", "offset");
            if (limit is < 1 or > 30) throw ReconcileException.Rejected("Limit must be between 1 and 30.", "limit");

            return await LoadStoreAsync(
                (discover, token) => discover.GetFeatured(token, offset, limit, PackageKindFilter.Extension),
                cancellationToken);
        });

    [McpServerTool(Name = "list_installed_extensions", ReadOnly = true, OpenWorld = false)]
    [Description("Lists extensions installed in the Beutl profile, the version loaded in this editor, and pending package changes.")]
    public ValueTask<ToolResult<ListResponse>> ListInstalledExtensions(CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            var app = RequireApplication();
            await editor.ExtensionStartupRestrictedMode.WaitAsync(cancellationToken).ConfigureAwait(false);
            using var lease = await app.Lock.LockAsync(cancellationToken).ConfigureAwait(false);
            var installed = app.GetResource<InstalledPackageRepository>().GetProfilePackages()
                .Where(package => PackageManager.ReadInstalledPackage(package)?.Tags.GetPackageKind() == PackageKind.Extension)
                .ToLookup(package => package.Id, StringComparer.OrdinalIgnoreCase);
            var loaded = app.GetResource<PackageManager>().LoadedPackage
                .Where(package => !package.SideLoad)
                .Select(package => new PackageIdentity(package.Name, NuGetVersion.Parse(package.Version)))
                .ToLookup(package => package.Id, StringComparer.OrdinalIgnoreCase);
            var (installs, uninstalls) = app.GetResource<PackageChangesQueue>().GetProfileChanges();
            // The queue is shared with materials and templates, so keep only changes that belong to extensions.
            PackageIdentity[] extensionInstalls = [.. installs.Where(IsExtension)];
            PackageIdentity[] extensionUninstalls = [.. uninstalls.Where(IsExtension)];
            var pending = extensionInstalls.ToLookup(package => package.Id, StringComparer.OrdinalIgnoreCase);
            var pendingRemoval = extensionUninstalls.Select(package => package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string[] names = [.. installed.Select(entry => entry.Key).Concat(loaded.Select(entry => entry.Key))
                .Concat(pending.Select(entry => entry.Key)).Concat(pendingRemoval)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
            return new ListResponse(BeutlApplication.Version, [.. names.Select(name =>
            {
                string? installedVersion = LatestVersion(installed[name]);
                string? loadedVersion = LatestVersion(loaded[name]);
                bool pendingUninstall = pendingRemoval.Contains(name);
                return new InstalledItem(name, installedVersion, loadedVersion, LatestVersion(pending[name]), pendingUninstall,
                    installedVersion != loadedVersion || pending.Contains(name) || pendingUninstall);
            })]);

            bool IsExtension(PackageIdentity package)
            {
                // An installed or loaded extension identifies every queued change for the same package.
                if (installed.Contains(package.Id) || loaded.Contains(package.Id))
                    return true;

                try
                {
                    LocalPackage? local = PackageManager.ReadInstalledPackage(package);
                    if (local is null)
                    {
                        string directory = Helper.ResolveInstalledDirectory(package);
                        if (Directory.Exists(directory))
                        {
                            using var reader = new PackageFolderReader(directory);
                            local = new LocalPackage(reader.NuspecReader);
                        }
                    }
                    if (local is not null)
                        return local.Tags.GetPackageKind() == PackageKind.Extension;

                    // A failed install can leave the archive without extracting it.
                    string archive = Helper.GetNupkgFilePath(package.Id, package.Version.ToString());
                    if (!File.Exists(archive))
                        return false;
                    using FileStream stream = File.OpenRead(archive);
                    return Helper.ReadLocalPackageFromNupkgFile(stream)?.Tags.GetPackageKind() == PackageKind.Extension;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    s_logger.LogWarning(ex, "Could not determine the kind of pending package {PackageId}.", package.Id);
                    return false;
                }
            }
        });

    // Destructive, the default: a reload replaces the extension's objects and clears undo histories.
    [McpServerTool(Name = "reload_extension", OpenWorld = false)]
    [Description("Loads an extension you are developing from its build output folder into the running editor, or reloads it after each rebuild, without closing the project. Its objects in the open scenes and its tool tabs come back as the new build, with their values and state; the undo history of the scenes that use it is cleared. The last build that loaded stays loaded across restarts. "
        + "To make one: when `dotnet` is missing, install the .NET SDK with dotnetup; create a class library whose project is `<Project Sdk=\"Beutl.Extensibility.Sdk/VERSION\">`, VERSION being beutlVersion from list_installed_extensions (on a development build of Beutl, the newest release before it), with the package source https://nuget.beditor.net/v3/index.json (guide: https://docs.beutl.beditor.net/extensions/create-csproj). Leave DebugApplication off, so the build is not copied to the sideload folder. "
        + "Build with `dotnet build`, then call this with the output folder. Types from the build are written `[AssemblyName]Namespace:Type` in apply_edit, or `[AssemblyName]:Type` when the namespace is the assembly name.")]
    public async Task<ToolResult<ReloadResponse>> ReloadExtension(
        [Description("Absolute path to the build output folder that holds the extension's assembly, such as bin/Debug/net11.0.")] string path,
        [Description("The extension's assembly name, when the folder does not show which assembly it is.")] string? assemblyName = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path))
                throw ReconcileException.Rejected("Provide an absolute path to the build output folder.", "path");
            var app = RequireApplication();
            if (await editor.ExtensionStartupRestrictedMode.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new ReconcileException(new ToolError("extension_restricted_mode",
                    "Beutl started without extensions after a crash, so none load until it restarts normally."));
            }

            // The same lock as install_extension, so that an install and a first load of the same name do not both pass
            // their conflict checks.
            using var lease = await app.Lock.LockAsync(cancellationToken).ConfigureAwait(false);
            var reloader = new DevelopmentExtensionReloader(
                app.GetResource<PackageManager>(),
                app.GetResource<InstalledPackageRepository>(),
                editor,
                editor.AppServices.GetService(typeof(INotificationService)) as INotificationService);
            DevelopmentReloadReport report = await reloader.ReloadAsync(path, assemblyName, cancellationToken)
                .ConfigureAwait(false);
            return ToolResult<ReloadResponse>.Success(new ReloadResponse(
                report.Name, BeutlApplication.Version,
                report.LoadError is not null ? "load_failed" : report.FirstLoad ? "loaded" : "reloaded",
                report.OldBuildCollected, report.ObjectsTakenOut, report.ObjectsNotTakenOut, report.ObjectsPutBack,
                report.ObjectsNotPutBack, report.TabsReopened, report.TabsMissing, report.HistoriesCleared > 0,
                report.LoadError));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ReconcileException ex)
        {
            return new ToolResult<ReloadResponse>(null, ex.Error);
        }
        catch (DevelopmentReloadException ex)
        {
            return ToolResult<ReloadResponse>.Failure(ex.Code, ex.Message, path);
        }
    }

    [McpServerTool(Name = "publish_extension", Destructive = false, OpenWorld = true)]
    [Description("Publishes a release of an extension to the Beutl Store with the signed-in user's Beutl account. "
        + "Pack it first with `dotnet pack`; the release takes its title from Title and its notes from PackageReleaseNotes in the project. "
        + "When the user has no project with the package ID yet, this creates one, hidden: the Store lists it only once update_store_project makes it public. "
        + "Returns published with projectCreated, listed (true only while the project and this release are both public) and the project as read_store_project returns it, "
        + "whose missing lists what its listing still lacks. "
        + "Errors: sign_in_required, extension_not_owned, version_exists, package_id_unavailable, invalid_package_id, invalid_package, "
        + "package_too_large, storage_quota_exceeded, publish_failed.")]
    public async Task<ToolResult<PublishResponse>> PublishExtension(
        [Description("Absolute path to the .nupkg file.")] string path,
        CancellationToken cancellationToken = default)
    {
        PackageToPublish? package = null;
        bool created = false;
        bool published = false;
        try
        {
            if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".nupkg", StringComparison.OrdinalIgnoreCase))
                throw ReconcileException.Rejected("Provide an absolute path to a .nupkg file.", "path");
            var app = RequireApplication();
            using var lifetime = app.CreateLifetimeLinkedTokenSource(cancellationToken);
            CancellationToken token = lifetime.Token;
            package = await PackagePublisher.ReadAsync(path, token).ConfigureAwait(false);

            // The owner's view tells a missing project from another user's, hidden ones included.
            DeveloperPackageResponse project;
            try
            {
                project = await StoreProjects.GetAsync(app, package.Id, token).ConfigureAwait(false);
            }
            catch (StoreProjectException ex) when (ex.Failure == StoreProjectFailure.ProjectNotFound)
            {
                project = await StoreProjects.CreateAsync(app, package.Id, token).ConfigureAwait(false);
                created = true;
            }

            PackagePublisher.RequireNewVersion(package, project.Releases.Select(release => release.Version));
            await PackagePublisher.PublishAsync(app, package, token).ConfigureAwait(false);
            published = true;

            project = await StoreProjects.GetAsync(app, package.Id, token).ConfigureAwait(false);
            bool listed = project.Published && PackagePublisher.HasVersion(package,
                project.Releases.Where(release => release.Published).Select(release => release.Version));
            return ToolResult<PublishResponse>.Success(new PublishResponse(package.Id, package.Version, "published",
                PackagePublisher.DashboardUrl(package.Id), created, listed, AgentHostStoreTools.ToProject(project)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ReconcileException ex)
        {
            return new ToolResult<PublishResponse>(null, ex.Error);
        }
        catch (PackagePublishException ex)
        {
            ToolError error = ex.Failure switch
            {
                PackagePublishFailure.SignInRequired => new ToolError("sign_in_required", ex.Message,
                    Hint: "Ask the user to sign in to Beutl, then call this again."),
                PackagePublishFailure.InvalidPackage => new ToolError("invalid_package", ex.Message, "path"),
                PackagePublishFailure.TooLarge => new ToolError("package_too_large", ex.Message, "path"),
                // The project went away after it was looked up.
                PackagePublishFailure.PackageNotFound => new ToolError("store_project_not_found", ex.Message,
                    Hint: "Call this again to create the project."),
                PackagePublishFailure.NotOwner => new ToolError("extension_not_owned", ex.Message,
                    Hint: "Use a package ID of the user's own project."),
                PackagePublishFailure.VersionExists => new ToolError("version_exists", ex.Message,
                    Hint: "Raise Version in the project and pack it again."),
                PackagePublishFailure.QuotaExceeded => new ToolError("storage_quota_exceeded", ex.Message),
                _ => new ToolError("publish_failed", ex.Message),
            };
            return new ToolResult<PublishResponse>(null, AfterPartialPublish(error));
        }
        catch (StoreProjectException ex)
        {
            ToolError error = ex.Failure switch
            {
                StoreProjectFailure.NotOwner => new ToolError("extension_not_owned", ex.Message,
                    Hint: "Use a package ID of the user's own project."),
                StoreProjectFailure.PackageNameUnavailable => new ToolError("package_id_unavailable", ex.Message, "path",
                    "Change PackageId in the project and pack it again."),
                StoreProjectFailure.InvalidPackageName => new ToolError("invalid_package_id", ex.Message, "path",
                    $"{AgentHostStoreTools.PackageIdRule} Change PackageId in the project and pack it again."),
                StoreProjectFailure.Failed => new ToolError("publish_failed", ex.Message),
                _ => AgentHostStoreTools.ToError(ex),
            };
            return new ToolResult<PublishResponse>(null, AfterPartialPublish(error));
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Publishing an extension failed.");
            // Once the Store took the release, only reading the project back can have failed.
            string message = published
                ? $"The release was published, but the project could not be read back ({ex.GetType().Name})."
                : $"The release could not be published ({ex.GetType().Name}).";
            return new ToolResult<PublishResponse>(null, AfterPartialPublish(new ToolError("publish_failed", message,
                Hint: "See the Beutl log for details.")));
        }
        finally
        {
            // What the Store accepted is told even when a later step failed.
            var lines = new List<string>();
            if (created)
                lines.Add(string.Format(ExtensionsStrings.StoreProject_Created, package!.Id));
            if (published)
                lines.Add(string.Format(ExtensionsStrings.Publish_Published, package!.Id, package.Version));
            if (lines.Count != 0)
                AgentHostStoreTools.Notify(editor, ExtensionsStrings.Publish_Title, string.Join(Environment.NewLine, lines), package!.Id);
        }

        ToolError AfterPartialPublish(ToolError error)
        {
            if (published)
                return AgentHostStoreTools.AfterPartialChange(error, "The release was published before this failed");
            if (created)
                return AgentHostStoreTools.AfterPartialChange(error, "A hidden project with this package ID was created before this failed");
            return error;
        }
    }

    [McpServerTool(Name = "install_extension", Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Installs a Beutl extension in the running editor and its profile. Supply one of packageId, path, or url. Returns installed, already_installed, or restart_required. A conflicting installed version is reported as an error; use update_extension to replace it.")]
    public async Task<ToolResult<InstallResponse>> InstallExtension(
        [Description("Beutl Store package ID, as returned by search_extensions or list_store_extensions.")] string? packageId = null,
        [Description("Exact Store release version. Omit to select the latest compatible release.")] string? version = null,
        [Description("Absolute path to a .nupkg file readable by this editor.")] string? path = null,
        [Description("HTTPS URL serving a .nupkg archive.")] string? url = null,
        CancellationToken cancellationToken = default)
        => await ChangePackageAsync(packageId, "extension_install_failed", "The extension could not be installed", async () =>
        {
            ValidateSource(packageId, version, path, url, out NuGetVersion? requestedVersion, out Uri? uri);
            var app = RequireApplication();
            using var lifetime = app.CreateLifetimeLinkedTokenSource(cancellationToken);
            CancellationToken token = lifetime.Token;
            using ExtensionInstallation installation = await ExtensionInstallation
                .BeginAsync(app, editor.ExtensionStartupRestrictedMode, token).ConfigureAwait(false);
            Release? release = null;
            if (packageId is not null)
            {
                if (requestedVersion is not null && installation.Find(new PackageIdentity(packageId, requestedVersion)) is { } existing)
                    return DescribeInstall(existing);

                release = await ResolveStoreReleaseAsync(app, packageId, version, token).ConfigureAwait(false);
                var identity = new PackageIdentity(release.Package.Name, NuGetVersion.Parse(release.Version.Value));
                if (installation.Find(identity) is { } installed)
                    return DescribeInstall(installed);
                installation.RequireNoPendingChange(identity.Id);
                await AcquireAsync(app, release, token).ConfigureAwait(false);
            }

            return DescribeInstall(await installation.InstallAsync(release, path, uri, token).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);

    [McpServerTool(Name = "update_extension", Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Has an installed extension replaced by another release from the Beutl Store when Beutl is started again, as the Extensions window does where it cannot update at once. No project is closed, and the installed version serves until then. Returns scheduled, up_to_date when that release is installed already, or extension_change_pending when it is but another change waits. Tell the user to restart Beutl; cancel_extension_change takes it back. To replace a build you are developing, use reload_extension.")]
    public async Task<ToolResult<UpdateResponse>> UpdateExtension(
        [Description("Package ID from list_installed_extensions.")] string packageId,
        [Description("Exact Store release version, which can also be an older one. Omit to select the latest compatible release.")] string? version = null,
        CancellationToken cancellationToken = default)
        => await ChangePackageAsync(packageId, "extension_update_failed", "The update could not be scheduled", async () =>
        {
            ValidateSource(packageId, version, path: null, url: null, out _, out _);
            var app = RequireApplication();
            using var lifetime = app.CreateLifetimeLinkedTokenSource(cancellationToken);
            CancellationToken token = lifetime.Token;
            using ExtensionInstallation installation = await ExtensionInstallation
                .BeginAsync(app, editor.ExtensionStartupRestrictedMode, token).ConfigureAwait(false);
            PackageIdentity installed = RequireInstalled(installation, packageId);
            Release release = await ResolveStoreReleaseAsync(app, installed.Id, version, token).ConfigureAwait(false);
            var identity = new PackageIdentity(installed.Id, NuGetVersion.Parse(release.Version.Value));
            // Without a version only a newer release is an update.
            if (identity.Version == installed.Version || (version is null && identity.Version < installed.Version))
            {
                // It does not stay so while another version or its removal waits, which cancel_extension_change takes back.
                installation.RequireNoPendingChange(installed.Id);
                return new UpdateResponse(installed.Id, installed.Version.ToString(), installed.Version.ToString(), "up_to_date", RestartRequired: false);
            }

            await AcquireAsync(app, release, token).ConfigureAwait(false);
            installation.ScheduleUpdate(identity);
            Notify(PackageNotifications.ScheduledUpdate, installed.Id);
            return new UpdateResponse(installed.Id, installed.Version.ToString(), identity.Version.ToString(), "scheduled", RestartRequired: true);
        }, cancellationToken).ConfigureAwait(false);

    [McpServerTool(Name = "uninstall_extension", Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Has an extension removed from the Beutl profile when Beutl is started again. No project is closed, and the extension works until then; afterwards, objects of it in projects stay as placeholders that keep their data until it is installed again. Returns scheduled. Tell the user to restart Beutl; cancel_extension_change takes it back.")]
    public async Task<ToolResult<ChangeResponse>> UninstallExtension(
        [Description("Package ID from list_installed_extensions.")] string packageId,
        CancellationToken cancellationToken = default)
        => await ChangePackageAsync(packageId, "extension_uninstall_failed", "The removal could not be scheduled", async () =>
        {
            using ExtensionInstallation installation = await BeginChangeAsync(packageId, cancellationToken).ConfigureAwait(false);
            PackageIdentity installed = RequireInstalled(installation, packageId);
            installation.ScheduleRemoval(installed.Id);
            Notify(PackageNotifications.ScheduledUninstallation, installed.Id);
            return new ChangeResponse(installed.Id, installed.Version.ToString(), "scheduled", RestartRequired: true);
        }, cancellationToken).ConfigureAwait(false);

    [McpServerTool(Name = "cancel_extension_change", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Takes back an install, update, or removal of an extension that waits for the next start of Beutl, whoever asked for it; list_installed_extensions shows them as pendingInstallVersion and pendingUninstall. Returns cancelled, or no_pending_change.")]
    public async Task<ToolResult<ChangeResponse>> CancelExtensionChange(
        [Description("Package ID from list_installed_extensions.")] string packageId,
        CancellationToken cancellationToken = default)
        => await ChangePackageAsync(packageId, "extension_change_failed", "The pending change could not be cancelled", async () =>
        {
            using ExtensionInstallation installation = await BeginChangeAsync(packageId, cancellationToken).ConfigureAwait(false);
            string? installed = installation.FindInstalled(packageId)?.Version.ToString();
            return new ChangeResponse(packageId, installed,
                installation.CancelScheduledChange(packageId) ? "cancelled" : "no_pending_change", RestartRequired: false);
        }, cancellationToken).ConfigureAwait(false);

    private async Task<ExtensionInstallation> BeginChangeAsync(string packageId, CancellationToken cancellationToken)
    {
        ValidateSource(packageId, version: null, path: null, url: null, out _, out _);
        return await ExtensionInstallation.BeginAsync(RequireApplication(), editor.ExtensionStartupRestrictedMode, cancellationToken)
            .ConfigureAwait(false);
    }

    private static PackageIdentity RequireInstalled(ExtensionInstallation installation, string packageId)
        => installation.FindInstalled(packageId)
            ?? throw new ReconcileException(new ToolError("extension_not_installed", $"'{packageId}' is not installed.", packageId,
                "Call list_installed_extensions for the installed ones, or install_extension to install it."));

    // Adds the package to the library of the signed-in user, as the Extensions window does before it downloads one.
    private static async Task AcquireAsync(BeutlApiApplication app, Release release, CancellationToken cancellationToken)
    {
        if (app.AuthenticatedUser.Value is not { } user) return;

        await user.RefreshAsync(cancellationToken).ConfigureAwait(false);
        await app.GetResource<Beutl.Api.Services.LibraryService>().Acquire(release.Package, cancellationToken).ConfigureAwait(false);
    }

    // The user sees what waits for the next start, as when they ask for it in the Extensions window.
    private void Notify(Action<INotificationService, string> show, string packageId)
    {
        if (editor.AppServices.GetService(typeof(INotificationService)) is INotificationService notifications)
            show(notifications, PackageDisplayNames.Default.GetName(packageId));
    }

    // Runs a change of a package and says why one failed.
    private static async Task<ToolResult<T>> ChangePackageAsync<T>(
        string? packageId, string code, string message, Func<Task<T>> change, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return ToolResult<T>.Success(await change().ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ReconcileException ex)
        {
            return new ToolResult<T>(null, ex.Error);
        }
        catch (ExtensionObstacleException ex)
        {
            return new ToolResult<T>(null, ex.Obstacle switch
            {
                ExtensionObstacle.Sideload => new ToolError("extension_version_conflict", ex.Message, ex.PackageId),
                ExtensionObstacle.PendingInstallation or ExtensionObstacle.PendingRemoval => new ToolError("extension_change_pending", ex.Message, ex.PackageId),
                _ => ReconcileException.Rejected(ex.Message, "packageId").Error,
            });
        }
        catch (PackageVersionConflictException ex)
        {
            return ToolResult<T>.Failure("extension_version_conflict", ex.Message, ex.Installed.Id);
        }
        catch (PackageArchiveConflictException ex)
        {
            return ToolResult<T>.Failure("extension_archive_conflict", ex.Message);
        }
        catch (PackageLicenseRequiredException ex)
        {
            return ToolResult<T>.Failure("extension_license_required", ex.Message, ex.Package.Id);
        }
        catch (Exception ex) when (ex is PackageTargetMismatchException or PackageApiMismatchException)
        {
            return ToolResult<T>.Failure("extension_incompatible", ex.Message, packageId);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return ToolResult<T>.Failure("extension_not_found", "The Store package or release was not found.", packageId);
        }
        // Only a package ID goes through the Store; a url or a path that fails is not the Store's doing.
        catch (Exception ex) when (packageId is not null && StoreRequestFailure.IsStoreRequestFailure(ex, cancellationToken))
        {
            return new ToolResult<T>(null, StoreRequestFailure.ToToolError(ex, packageId, StoreRetryHint));
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "{Message}.", message);
            return ToolResult<T>.Failure(code, $"{message} ({ex.GetType().Name}).", packageId,
                "See the Beutl log for details.");
        }
    }

    private static async Task<Release> ResolveStoreReleaseAsync(BeutlApiApplication app, string packageId, string? version,
        CancellationToken cancellationToken)
    {
        Package package = await app.GetResource<DiscoverService>().GetPackage(packageId, cancellationToken).ConfigureAwait(false);
        if (package.Tags.Value.GetPackageKind() != PackageKind.Extension)
            throw ReconcileException.Rejected($"'{packageId}' is not an extension package.", "packageId");
        if (IsPaid(package) && !package.Owned.Value)
            throw new ReconcileException(new ToolError("extension_purchase_required",
                $"'{packageId}' must be purchased in the Beutl Store before installation.", packageId));

        Release? release = version is not null
            ? await package.GetReleaseAsync(version, cancellationToken).ConfigureAwait(false)
            : await package.GetLatestCompatibleReleaseAsync(cancellationToken,
                automaticUpdateHost: NuGetVersion.Parse(BeutlApplication.Version)).ConfigureAwait(false);
        if (release is null || !release.CanInstall())
            throw new PackageTargetMismatchException($"No requested release of '{packageId}' supports Beutl {BeutlApplication.Version}.");
        if (release.AssetId.Value is null)
            throw new ReconcileException(new ToolError("extension_not_found", $"Release {release.Version.Value} has no archive.", packageId));
        return release;
    }

    private static void ValidateSource(string? packageId, string? version, string? path, string? url,
        out NuGetVersion? parsedVersion, out Uri? uri)
    {
        if (new[] { packageId, path, url }.Count(value => value is not null) != 1)
            throw ReconcileException.Rejected("Supply exactly one of packageId, path or url.");
        if (packageId is not null && !PackageIdValidator.IsValidPackageId(packageId))
            throw ReconcileException.Rejected("Provide a valid NuGet package ID.", "packageId");

        parsedVersion = null;
        if (version is not null && (packageId is null || !NuGetVersion.TryParse(version, out parsedVersion)))
            throw ReconcileException.Rejected("Version must be a NuGet version and is available only with packageId.", "version");

        if (path is not null && (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".nupkg", StringComparison.OrdinalIgnoreCase)))
            throw ReconcileException.Rejected("Provide an absolute path to a .nupkg file.", "path");
        uri = null;
        if (url is not null && (!Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0))
            throw ReconcileException.Rejected("Provide an HTTPS URL without embedded credentials.", "url");
    }

    private static InstallResponse DescribeInstall(InstalledExtension extension)
        => new(extension.Package.Id, extension.Package.Version.ToString(),
            extension.WasThere ? "already_installed" : extension.IsLoaded ? "installed" : "restart_required",
            extension.IsLoaded, RestartRequired: !extension.IsLoaded);

    private static string? LatestVersion(IEnumerable<PackageIdentity> packages)
        => packages.MaxBy(package => package.Version)?.Version?.ToString();

    private async ValueTask<SearchResponse> LoadStoreAsync(
        Func<DiscoverService, CancellationToken, Task<Package[]>> load,
        CancellationToken cancellationToken)
    {
        var app = RequireApplication();
        using var lifetime = app.CreateLifetimeLinkedTokenSource(cancellationToken);
        CancellationToken token = lifetime.Token;
        var discover = app.GetResource<DiscoverService>();
        try
        {
            using (await discover.Lock.LockAsync(token).ConfigureAwait(false))
            {
                // The Store computes ownership from the bearer token, so refresh an expired one first.
                if (app.AuthenticatedUser.Value is { } user)
                    await user.RefreshAsync(token).ConfigureAwait(false);
                return ToResponse(await load(discover, token).ConfigureAwait(false));
            }
        }
        catch (Exception ex) when (StoreRequestFailure.IsStoreRequestFailure(ex, cancellationToken))
        {
            throw new ReconcileException(StoreRequestFailure.ToToolError(ex, target: null, StoreRetryHint));
        }
    }

    private static SearchResponse ToResponse(IEnumerable<Package> packages)
        => new([.. packages.Select(package => new SearchItem(package.Name,
            package.DisplayName.Value, package.Owner.Name, package.ShortDescription.Value, IsPaid(package), package.Owned.Value))]);

    private static bool IsPaid(Package package) => package.Paid.Value || package.Price.Value is > 0;

    private BeutlApiApplication RequireApplication()
        => editor.ApiApplication ?? throw new ReconcileException(new ToolError(ErrorCode.LiveUnavailable,
            "Extension management is unavailable in this Beutl instance."));
}
