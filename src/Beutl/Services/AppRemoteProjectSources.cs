using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Rendering;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.PreviewStreaming;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Utilities;
using Beutl.ViewModels.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// Creating projects from templates on behalf of phones (#50).
internal interface IRemoteProjectCreator
{
    Task<IReadOnlyList<RemoteProjectTemplate>> ListTemplatesAsync(CancellationToken cancellationToken);

    // Creates and opens the project on the current window, and returns the new project file's full path.
    Task<string> CreateProjectAsync(string templateId, string? name, CancellationToken cancellationToken);
}

// Lists the hosted repositories of the signed-in desktop account that are not cloned on the host yet (#5563).
internal interface IRemoteHostedRepositorySource
{
    Task<IReadOnlyList<RemoteHostedRepository>> ListHostedRepositoriesAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<RemoteHostedRepository>> ListHostedRepositoriesAsync(
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    ) => ListHostedRepositoriesAsync(cancellationToken);
}

// The app's project list for phones: the recent projects of the start screen, the projects loaded in any window, the
// agent runtime's turns and threads, and the thumbnails; the projects phones open, loaded in the background of the
// current window; and the Agent tab hosts of the windows, which run what phones do to threads.
internal sealed class AppRemoteProjectSources
    : IRemoteProjectSources,
        IRemoteProjectLoader,
        IRemoteProjectCreator,
        IRemoteHostedRepositorySource,
        IRemoteHostedRepositoryLoader,
        IRemoteFileOfferSource,
        IRemoteExportHost,
        IRemoteThreadSource,
        IRemoteAgentHosts,
        IRemoteSceneSource,
        IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<AppRemoteProjectSources>();
    private const int MaxRetainedExports = 20;
    private const int MaxRunningExports = 2;
    private static readonly TimeSpan ExportRetention = TimeSpan.FromHours(24);
    private readonly BeutlApplication _app;
    private readonly ViewConfig _view;
    private readonly AgentRuntimeManager _agents;
    private readonly LoadedProjects _ledger;
    private readonly SceneRenderServices _renderServices;
    private readonly EditorConfig _editorConfig;
    private readonly BeutlApiApplication _api;
    private readonly GlobalConfiguration _configuration;
    private readonly IServiceProvider? _appServices;
    private readonly Func<string, bool> _directoryExists;
    private readonly SemaphoreSlim _projectCreation = new(1, 1);
    private readonly SemaphoreSlim _hostedClone = new(1, 1);
    private readonly object _hostedClonesGate = new();

    // Repositories cloned for a phone, kept until their projects are listed, so overlapping opens reuse one clone.
    private readonly Dictionary<Guid, string> _hostedClones = [];
    private readonly object _exportsGate = new();
    private readonly Dictionary<string, ExportEntry> _exports = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _activeOffers = new(StringComparer.Ordinal);
    private long _exportAuthorityEpoch;
    private readonly HashSet<string> _pendingExportDeletes = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
    );

    // renderServices: what phones' scenes are rendered with, as the preview renders: the app's decoders, and its editor
    // and proxy settings. The fonts are those of the scene's project instead, which only its session has.
    public AppRemoteProjectSources(
        BeutlApplication app,
        ViewConfig view,
        AgentRuntimeManager agents,
        LoadedProjects ledger,
        SceneRenderServices renderServices,
        EditorConfig editorConfig,
        BeutlApiApplication api,
        GlobalConfiguration configuration,
        IServiceProvider? appServices = null,
        Func<string, bool>? directoryExists = null
    )
    {
        _directoryExists = directoryExists ?? Directory.Exists;
        _renderServices = renderServices;
        _editorConfig = editorConfig;
        _app = app;
        _ledger = ledger;
        _view = view;
        _agents = agents;
        _api = api;
        _configuration = configuration;
        _appServices = appServices;
        _view.RecentProjects.CollectionChanged += OnListChanged;
        _app.Projects.CollectionChanged += OnProjectsChanged;
        _agents.ThreadActivityChanged += OnThreadActivityChanged;
        _agents.ThreadsChanged += OnProjectChanged;
        _ledger.ThumbnailSaved += OnProjectChanged;
    }

    public event Action<string?>? Changed;

    public event Action<Project>? ProjectUnloaded;

    // Test seam: exports with these encoders instead of the registered ones.
    internal EncoderRegistration? Encoders { get; init; }

    public Task<IReadOnlyList<string>> GetRecentProjectsAsync() =>
        OnUIThreadAsync<IReadOnlyList<string>>(() => [.. _view.RecentProjects]);

    public Task<IReadOnlyList<string>> GetOpenProjectsAsync() =>
        OnUIThreadAsync<IReadOnlyList<string>>(() =>
            [
                .. _app
                    .Projects.Select(project => project.Uri is { IsFile: true } uri ? uri.LocalPath : null)
                    .OfType<string>(),
            ]
        );

    public IReadOnlyList<AgentThreadActivity> GetActiveThreads() => _agents.GetActiveThreads();

    public Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(
        string projectFile,
        CancellationToken cancellationToken
    ) => _agents.ListThreadsAsync(projectFile, cancellationToken);

    public string GetThumbnailPath(string projectFile) => ProjectThumbnailService.GetPath(projectFile);

    public async Task<IReadOnlyList<RemoteProjectTemplate>> ListTemplatesAsync(CancellationToken cancellationToken)
    {
        var templates = ProjectTemplateItem
            .CreateBuiltIn()
            .Select(template => ToRemoteTemplate(template, isUserTemplate: false))
            .ToList();
        IReadOnlyList<ProjectTemplateItem> userTemplates = await ProjectTemplateLibrary
            .CreateDefault()
            .LoadAsync(cancellationToken)
            .ConfigureAwait(false);
        templates.AddRange(userTemplates.Select(template => ToRemoteTemplate(template, isUserTemplate: true)));
        return templates;
    }

    public Task<string> CreateProjectAsync(string templateId, string? name, CancellationToken cancellationToken) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Told at once when there is no window, without waiting for the disk.
            _ = ProjectHost();
            await _projectCreation.WaitAsync(cancellationToken);
            try
            {
                ProjectTemplateItem? template = ProjectTemplateItem
                    .CreateBuiltIn()
                    .FirstOrDefault(item => item.Id == templateId);
                if (template is null)
                {
                    IReadOnlyList<ProjectTemplateItem> userTemplates = await ProjectTemplateLibrary
                        .CreateDefault()
                        .LoadAsync(cancellationToken);
                    template = userTemplates.FirstOrDefault(item => item.Id == templateId)
                        ?? throw new RemoteRpcException(
                            RemoteErrorCodes.InvalidParams,
                            "The project template is not available."
                        );
                }

                // Default-name selection and creation run together here, so overlapping nameless requests pick
                // distinct folders instead of racing for the same ProjectN.
                string location = CreateNewProjectViewModel.GetDefaultLocation(_configuration);
                string projectName;
                if (string.IsNullOrWhiteSpace(name))
                {
                    projectName = await NewDocumentValidation.AskDiskAsync(
                        () =>
                            NewDocumentValidation.UniqueName(location, "Project", _directoryExists, cancellationToken),
                        cancellationToken
                    );
                }
                else
                {
                    projectName = name.Trim();
                    if (projectName.Length > 120 || projectName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The project name is not valid.");
                    if (
                        await NewDocumentValidation.AskDiskAsync(
                            () => _directoryExists(Path.Combine(location, projectName)),
                            cancellationToken
                        )
                    )
                        throw new RemoteRpcException(
                            RemoteErrorCodes.InvalidParams,
                            "A project folder with that name already exists."
                        );
                }

                cancellationToken.ThrowIfCancellationRequested();
                // The window the request began with can have closed while the UI thread was free.
                ProjectService projects = ProjectHost();
                Project? project = template.IsUserTemplate
                    ? await projects.CreateProjectFromTemplate(
                        template.PackagePath!,
                        projectName,
                        location,
                        beforeOpening: null
                    )
                    : await projects.CreateProject(
                        template.Width,
                        template.Height,
                        FrameRateText.Parse(template.FrameRate)!.Value,
                        template.SampleRate,
                        projectName,
                        location,
                        beforeOpening: null,
                        template.ChannelLayout
                    );
                if (project?.Uri is not { IsFile: true } uri)
                    throw new RemoteRpcException(RemoteErrorCodes.InternalError, "Beutl could not create the project.");
                return uri.LocalPath;
            }
            finally
            {
                _projectCreation.Release();
            }
        });

    // The projects of the current window, which a project a phone creates goes to.
    private ProjectService ProjectHost()
    {
        if (_ledger.Current is not { } window || !window.Services.Any())
            throw new RemoteRpcException(
                RemoteErrorCodes.ProjectHostUnavailable,
                "Beutl has no window to create a project in."
            );
        return window.Services.First().Projects;
    }

    private static RemoteProjectTemplate ToRemoteTemplate(ProjectTemplateItem template, bool isUserTemplate) =>
        new(
            template.Id,
            template.Name,
            template.Width,
            template.Height,
            template.FrameRate,
            isUserTemplate,
            template.FrameLabel
        );

    public async Task<IReadOnlyList<RemoteHostedRepository>> ListHostedRepositoriesAsync(
        CancellationToken cancellationToken
    ) => await ListHostedRepositoriesAsync(_api.AuthenticatedUser.Value, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<RemoteHostedRepository>> ListHostedRepositoriesAsync(
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    )
    {
        if (!ReferenceEquals(expectedUser, _api.AuthenticatedUser.Value))
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "The desktop account changed. Reconnect to this desktop."
            );
        if (expectedUser is not { } user)
            return [];
        HostedGitRepositoryService service = _api.GetResource<HostedGitRepositoryService>();
        IReadOnlyList<GitRepositorySummary> repositories;
        try
        {
            repositories = await service.ListAsync(cancellationToken, user).ConfigureAwait(false);
        }
        catch (HostedGitApiException ex)
        {
            throw new RemoteRpcException(RemoteErrorCodes.InternalError, ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            throw new RemoteRpcException(RemoteErrorCodes.InternalError, ex.Message);
        }

        string[] paths = await OnUIThreadAsync(() => _view.RecentProjects.Distinct(StringComparer.Ordinal).ToArray());
        var locator = new LocalRepositoryLocator(new GitInstallationLocator(_configuration.VersionControlConfig));
        SharedMediaFolderService? sharedMediaFolders = _appServices?.GetService<SharedMediaFolderService>();
        Task<Dictionary<string, Guid>> localTask = locator.FindProjectRepositoriesAsync(
            paths,
            repositories,
            cancellationToken
        );
        Task<HashSet<Guid>> sharedMediaTask = sharedMediaFolders is null
            ? Task.FromResult(new HashSet<Guid>())
            : SharedMediaHostedRepositories.FindLocalAsync(sharedMediaFolders.Current, repositories, cancellationToken);
        await Task.WhenAll(localTask, sharedMediaTask).ConfigureAwait(false);
        Dictionary<string, Guid> local = localTask.Result;
        var cloned = local.Values.ToHashSet();
        cloned.UnionWith(sharedMediaTask.Result);
        var listedPaths = paths.Select(NormalizePath).ToHashSet(PathComparer);
        lock (_hostedClonesGate)
        {
            foreach (
                Guid stale in _hostedClones.Where(pair => !File.Exists(pair.Value)).Select(pair => pair.Key).ToArray()
            )
                _hostedClones.Remove(stale);
            // Keep cached clones for reuse, but only hide a repository once its project is in the recent list; a
            // clone whose load failed stays selectable so the phone can retry.
            cloned.UnionWith(
                _hostedClones.Where(pair => listedPaths.Contains(NormalizePath(pair.Value))).Select(pair => pair.Key)
            );
        }
        return repositories
            .Where(repository =>
                Guid.TryParseExact(repository.Id, "D", out Guid id)
                && id != Guid.Empty
                && !cloned.Contains(id)
                && !SharedMediaHostedRepositories.IsMedia(repository)
            )
            .OrderByDescending(repository => repository.UpdatedAt)
            .Select(repository => new RemoteHostedRepository(repository.Id, repository.Name, repository.UpdatedAt))
            .ToArray();
    }

    public async Task<string> CloneHostedRepositoryAsync(string repositoryId, CancellationToken cancellationToken) =>
        await CloneHostedRepositoryAsync(repositoryId, _api.AuthenticatedUser.Value, cancellationToken)
            .ConfigureAwait(false);

    public async Task<string> CloneHostedRepositoryAsync(
        string repositoryId,
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    )
    {
        if (!Guid.TryParseExact(repositoryId, "D", out Guid id) || id == Guid.Empty)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The hosted repository ID is not valid.");
        if (expectedUser is null)
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "Sign in to Beutl on the desktop to clone hosted repositories."
            );
        if (!ReferenceEquals(expectedUser, _api.AuthenticatedUser.Value))
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "The desktop account changed. Reconnect to this desktop."
            );
        AuthenticatedUser user = expectedUser;

        HostedGitRepositoryService service = _api.GetResource<HostedGitRepositoryService>();
        await _hostedClone.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<GitRepositorySummary> repositories;
            try
            {
                repositories = await service.ListAsync(cancellationToken, user).ConfigureAwait(false);
            }
            catch (HostedGitApiException ex)
            {
                throw HostedCloneError(ex);
            }
            GitRepositorySummary repository = repositories.FirstOrDefault(item =>
                Guid.TryParseExact(item.Id, "D", out Guid itemId) && itemId == id
            )
                ?? throw new RemoteRpcException(
                    RemoteErrorCodes.InvalidParams,
                    "The hosted repository is not available."
                );

            if (TryGetHostedClone(id, out string remembered))
            {
                var rememberedInstallation = new GitInstallationLocator(_configuration.VersionControlConfig);
                var rememberedLocator = new LocalRepositoryLocator(rememberedInstallation, _api);
                if (
                    await rememberedLocator
                        .FindProjectAsync([remembered], id, cancellationToken)
                        .ConfigureAwait(false) is
                    { } verified
                )
                {
                    return verified;
                }
                ForgetHostedClone(id);
            }

            string[] paths = await OnUIThreadAsync(() =>
                _view.RecentProjects.Distinct(StringComparer.Ordinal).ToArray()
            );
            var installation = new GitInstallationLocator(_configuration.VersionControlConfig);
            var locator = new LocalRepositoryLocator(installation, _api);
            if (await locator.FindProjectAsync(paths, id, cancellationToken).ConfigureAwait(false) is { } existing)
            {
                return existing;
            }

            string parent = await OnUIThreadAsync(() => CreateNewProjectViewModel.GetDefaultLocation(_configuration));
            try
            {
                Directory.CreateDirectory(parent);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The phone shows this message, which names no path of the desktop.
                s_logger.LogWarning(ex, "Could not create the folder for a hosted clone at {Directory}.", parent);
                throw new RemoteRpcException(
                    RemoteErrorCodes.InternalError,
                    "The default project location is not available. Change it in Beutl's settings on the desktop."
                );
            }
            string folder = RepositoryFolderName(repository.Name);
            string candidate = folder;
            for (
                int number = 2;
                Directory.Exists(Path.Combine(parent, candidate)) || File.Exists(Path.Combine(parent, candidate));
                number++
            )
            {
                candidate = $"{folder}-{number}";
            }
            string destination = Path.Combine(parent, candidate);
            await Task.Run(() => GitRepositoryCloner.CheckDestination(destination), cancellationToken)
                .ConfigureAwait(false);
            var cloner = new GitRepositoryCloner(installation);
            bool cloned = false;
            void Cleanup()
            {
                if (!cloned)
                    return;
                try
                {
                    // Git marks object files read-only on Windows, which blocks deleting the checkout first.
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                    };
                    foreach (string file in Directory.EnumerateFiles(destination, "*", options))
                    {
                        FileAttributes attributes = File.GetAttributes(file);
                        if (attributes.HasFlag(FileAttributes.ReadOnly))
                            File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                    }
                    Directory.Delete(destination, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    s_logger.LogWarning(ex, "Could not remove a failed hosted clone at {Directory}.", destination);
                }
            }

            try
            {
                return await HostedGitRepositoryConnection
                    .ConfigureAsync(
                        service,
                        user,
                        repository,
                        async (remote, token) =>
                        {
                            await cloner
                                .CloneAsync(remote, destination, revision: null, progress: null, token)
                                .ConfigureAwait(false);
                            cloned = true;
                            // Validate the checkout inside the credential setup so a no-project or cancelled discovery
                            // revokes the temporary write token too.
                            string[] files = await Task.Run(
                                    () => GitRepositoryCloner.FindProjectFiles(destination, token).ToArray(),
                                    token
                                )
                                .ConfigureAwait(false);
                            if (files.Length == 0)
                                throw new RemoteRpcException(
                                    RemoteErrorCodes.InvalidParams,
                                    "The hosted repository has no Beutl project."
                                );
                            string projectFile = files.FirstOrDefault(file =>
                                string.Equals(
                                    Path.GetFileNameWithoutExtension(file),
                                    repository.Name,
                                    StringComparison.OrdinalIgnoreCase
                                )
                            ) ?? files[0];
                            // Remember the checkout inside the token setup so a failure here also revokes the temporary
                            // write token before the checkout is removed. Listing it waits until the load succeeds.
                            RememberHostedClone(id, projectFile);
                            return projectFile;
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (HostedGitApiException ex)
            {
                Cleanup();
                throw HostedCloneError(ex);
            }
            catch (GitOperationException ex)
            {
                Cleanup();
                throw new RemoteRpcException(RemoteErrorCodes.InternalError, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                Cleanup();
                throw new RemoteRpcException(RemoteErrorCodes.InternalError, ex.Message);
            }
            catch
            {
                Cleanup();
                throw;
            }
        }
        finally
        {
            _hostedClone.Release();
        }
    }

    private static string RepositoryFolderName(string name)
    {
        string sanitized = PortableFileName.RemoveInvalidCharacters(name).Trim().TrimEnd('.');
        if (sanitized.Length == 0)
            return "Repository";
        return PortableFileName.IsWindowsReservedName(sanitized) ? $"_{sanitized}" : sanitized;
    }

    private bool TryGetHostedClone(Guid id, out string projectFile)
    {
        lock (_hostedClonesGate)
        {
            if (_hostedClones.TryGetValue(id, out projectFile!))
            {
                if (File.Exists(projectFile))
                    return true;
                _hostedClones.Remove(id);
            }
        }
        projectFile = string.Empty;
        return false;
    }

    private void ForgetHostedClone(Guid id)
    {
        lock (_hostedClonesGate)
        {
            _hostedClones.Remove(id);
        }
    }

    private void RememberHostedClone(Guid id, string projectFile)
    {
        lock (_hostedClonesGate)
            _hostedClones[id] = projectFile;
    }

    public Task IncludeProjectAsync(string projectFile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return OnUIThreadAsync(() =>
        {
            _view.UpdateRecentProject(projectFile);
            return true;
        });
    }

    public Task<RemoteFileOffer?> FindDownloadAsync(string offerId, CancellationToken cancellationToken) =>
        FindDownloadAsync(offerId, _api.AuthenticatedUser.Value, cancellationToken);

    public Task<RemoteFileOffer?> FindDownloadAsync(
        string offerId,
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    )
    {
        lock (_exportsGate)
        {
            PruneExportsLocked();
            string account = expectedUser?.Profile.Id ?? "";
            if (
                !_exports.TryGetValue(offerId, out ExportEntry? entry)
                || entry.State != RemoteExportState.Completed
                || !string.Equals(entry.OwnerAccount, account, StringComparison.Ordinal)
                || !File.Exists(entry.OutputPath)
            )
                return Task.FromResult<RemoteFileOffer?>(null);
            _activeOffers[offerId] = _activeOffers.GetValueOrDefault(offerId) + 1;
            return Task.FromResult<RemoteFileOffer?>(
                new RemoteFileOffer(entry.OutputPath, entry.FileName, "video/mp4")
            );
        }
    }

    public void ReleaseDownload(string offerId)
    {
        lock (_exportsGate)
        {
            if (!_activeOffers.TryGetValue(offerId, out int count))
                return;
            if (count <= 1)
                _activeOffers.Remove(offerId);
            else
                _activeOffers[offerId] = count - 1;
        }
    }

    public async Task<RemoteExport> StartExportAsync(
        string exportId,
        string projectId,
        string projectFile,
        string? scenePath,
        string ownerAccount,
        Action<RemoteExport> changed,
        CancellationToken cancellationToken
    )
    {
        if (_appServices is null)
            throw new RemoteRpcException(RemoteErrorCodes.InternalError, "Exporting from a phone is not available.");
        long authorityEpoch;
        lock (_exportsGate)
            authorityEpoch = _exportAuthorityEpoch;
        cancellationToken.ThrowIfCancellationRequested();
        RemotePlaybackScene? found = await FindSceneAsync(projectFile, scenePath, cancellationToken)
            .ConfigureAwait(false);
        if (found is null)
            throw new RemoteRpcException(
                RemoteErrorCodes.ProjectNotOpen,
                "The project is not loaded. Open it with projects/open first."
            );
        Scene scene = await Dispatcher
            .UIThread.InvokeAsync(() => SceneSnapshot.Create(found.Scene))
            .GetTask()
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        string directory = ExportDirectoryPath;
        Directory.CreateDirectory(directory);
        string stem = TruncateUtf8(SafeFileName(Path.GetFileNameWithoutExtension(projectFile)), 255 - 1 - 32 - 4);
        string fileName = $"{stem}-{exportId}.mp4";
        string outputPath = Path.Combine(directory, fileName);
        var entry = new ExportEntry(exportId, projectId, ownerAccount, scene, outputPath, fileName)
        {
            TotalFrames = (int)ExportRange.FrameCount(scene, ExportRange.From(scene), scene.GetFrameRate()),
        };
        lock (_exportsGate)
        {
            if (_exportAuthorityEpoch != authorityEpoch)
                throw new RemoteSessionClosedException("The export authority changed.");
            PruneExportsLocked();
            if (_exports.Values.Count(entry => entry.State == RemoteExportState.Running) >= MaxRunningExports)
                throw new RemoteRpcException(
                    RemoteErrorCodes.InvalidParams,
                    "Too many exports are running. Wait for one to finish before starting another."
                );
            _exports[exportId] = entry;
            PruneExportsLocked();
        }
        changed(entry.Snapshot());
        _ = RunExportAsync(entry, found.Services, changed);
        return entry.Snapshot();
    }

    public RemoteExport? GetExport(string exportId, string ownerAccount)
    {
        lock (_exportsGate)
        {
            PruneExportsLocked();
            return
                _exports.TryGetValue(exportId, out ExportEntry? entry)
                && string.Equals(entry.OwnerAccount, ownerAccount, StringComparison.Ordinal)
                ? entry.Snapshot()
                : null;
        }
    }

    public RemoteExport? CancelExport(string exportId, string ownerAccount)
    {
        ExportEntry? entry;
        lock (_exportsGate)
        {
            PruneExportsLocked();
            if (
                !_exports.TryGetValue(exportId, out entry)
                || !string.Equals(entry.OwnerAccount, ownerAccount, StringComparison.Ordinal)
            )
                return null;
            if (entry.State == RemoteExportState.Running)
            {
                try
                {
                    entry.Stop.Cancel();
                }
                catch (ObjectDisposedException) { }
            }
            return entry.Snapshot();
        }
    }

    public void CancelRunningExports()
    {
        lock (_exportsGate)
        {
            _exportAuthorityEpoch++;
            foreach (ExportEntry entry in _exports.Values)
            {
                if (entry.State != RemoteExportState.Running)
                    continue;
                try
                {
                    entry.Stop.Cancel();
                }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task RunExportAsync(
        ExportEntry entry,
        SceneRenderServices renderServices,
        Action<RemoteExport> changed
    )
    {
        try
        {
            IServiceProvider services = _appServices!;
            DecoderRegistry decoders = renderServices.Decoders ?? services.GetRequiredService<DecoderRegistry>();
            FontManager fonts = renderServices.Fonts ?? services.GetRequiredService<FontManager>();
            var exporter = new VideoExporter(Encoders ?? new EncoderRegistration(services), decoders);
            Scene scene = entry.Scene;
            await exporter
                .ExportAsync(
                    scene,
                    entry.OutputPath,
                    scene.GetFrameRate(),
                    scene.GetSampleRate(),
                    1f,
                    entry.Stop.Token,
                    fonts,
                    onProgress: (done, total) => ReportExport(entry, done, total, changed)
                )
                .ConfigureAwait(false);
            lock (_exportsGate)
            {
                entry.State = RemoteExportState.Completed;
                entry.FinishedAt = DateTimeOffset.UtcNow;
                entry.CompletedFrames = Math.Max(entry.TotalFrames, 1);
                entry.TotalFrames = Math.Max(entry.TotalFrames, entry.CompletedFrames);
                entry.Message = null;
            }
            changed(entry.Snapshot());
        }
        catch (OperationCanceledException)
        {
            lock (_exportsGate)
            {
                entry.State = RemoteExportState.Cancelled;
                entry.FinishedAt ??= DateTimeOffset.UtcNow;
                entry.Message ??= "Cancelled";
            }
            changed(entry.Snapshot());
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            lock (_exportsGate)
            {
                entry.State = RemoteExportState.Failed;
                entry.FinishedAt ??= DateTimeOffset.UtcNow;
                entry.Message = ex.Message;
            }
            changed(entry.Snapshot());
        }
    }

    private void ReportExport(ExportEntry entry, long done, long total, Action<RemoteExport> changed)
    {
        RemoteExport? snapshot = null;
        lock (_exportsGate)
        {
            if (entry.State != RemoteExportState.Running)
                return;
            entry.CompletedFrames = (int)Math.Min(done, int.MaxValue);
            entry.TotalFrames = (int)Math.Max(0, Math.Min(total, int.MaxValue));
            long now = Environment.TickCount64;
            if (done >= total || now - entry.LastReportedAt >= 100)
            {
                entry.LastReportedAt = now;
                snapshot = entry.Snapshot();
            }
        }
        if (snapshot is not null)
            changed(snapshot);
    }

    private void PruneExportsLocked()
    {
        foreach (string pending in _pendingExportDeletes.ToArray())
        {
            try
            {
                if (File.Exists(pending))
                    File.Delete(pending);
                _pendingExportDeletes.Remove(pending);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A locked file stays in the retry set for the next cleanup.
            }
        }
        try
        {
            string directory = ExportDirectoryPath;
            if (Directory.Exists(directory))
            {
                var known = _exports.Values.Select(entry => entry.OutputPath).ToHashSet(StringComparer.Ordinal);
                DateTime cutoffFiles = DateTime.UtcNow - ExportRetention;
                foreach (string path in Directory.EnumerateFiles(directory, "*.mp4"))
                {
                    if (known.Contains(path) || File.GetLastWriteTimeUtc(path) >= cutoffFiles)
                        continue;
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _pendingExportDeletes.Add(path);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Export directory cleanup is best effort.
        }
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - ExportRetention;
        foreach ((string id, ExportEntry entry) in _exports.ToArray())
        {
            if (
                entry.State != RemoteExportState.Running
                && (entry.FinishedAt ?? entry.CreatedAt) < cutoff
                && !_activeOffers.ContainsKey(id)
            )
                RemoveExportLocked(id, entry);
        }
        if (_exports.Count <= MaxRetainedExports)
            return;
        foreach (
            (string id, ExportEntry entry) in _exports
                .OrderBy(pair => pair.Value.FinishedAt ?? pair.Value.CreatedAt)
                .ToArray()
        )
        {
            if (_exports.Count <= MaxRetainedExports)
                break;
            if (entry.State == RemoteExportState.Running || _activeOffers.ContainsKey(id))
                continue;
            RemoveExportLocked(id, entry);
        }
    }

    private void RemoveExportLocked(string id, ExportEntry entry)
    {
        _exports.Remove(id);
        try
        {
            if (File.Exists(entry.OutputPath))
                File.Delete(entry.OutputPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next cleanup attempt removes a file that could not be deleted.
            _pendingExportDeletes.Add(entry.OutputPath);
        }
        try
        {
            entry.Stop.Dispose();
        }
        catch (ObjectDisposedException) { }
    }

    private static string SafeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string sanitized = new string(
            name.Where(character => !char.IsControl(character) && !invalid.Contains(character)).ToArray()
        )
            .Trim()
            .TrimEnd('.');
        return sanitized.Length == 0 ? "export" : sanitized;
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        var builder = new System.Text.StringBuilder();
        int used = 0;
        foreach (System.Text.Rune rune in value.EnumerateRunes())
        {
            int length = rune.Utf8SequenceLength;
            if (used + length > maxBytes)
                break;
            builder.Append(rune.ToString());
            used += length;
        }
        return builder.ToString();
    }

    private static string ExportDirectoryPath =>
        Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "remote-control", "exports");

    private sealed class ExportEntry(
        string exportId,
        string projectId,
        string ownerAccount,
        Scene scene,
        string outputPath,
        string fileName
    )
    {
        public string ExportId { get; } = exportId;
        public string ProjectId { get; } = projectId;
        public string OwnerAccount { get; } = ownerAccount;
        public Scene Scene { get; } = scene;
        public string OutputPath { get; } = outputPath;
        public string FileName { get; } = fileName;
        public string ScenePath => Scene.Uri?.LocalPath ?? "";
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public RemoteExportState State { get; set; } = RemoteExportState.Running;
        public int CompletedFrames { get; set; }
        public int TotalFrames { get; set; }
        public string? Message { get; set; }
        public long LastReportedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public CancellationTokenSource Stop { get; } = new();

        public RemoteExport Snapshot() =>
            new(
                ExportId,
                ProjectId,
                ScenePath,
                State,
                CompletedFrames,
                TotalFrames,
                State == RemoteExportState.Completed ? FileName : null,
                State == RemoteExportState.Completed ? "video/mp4" : null,
                State == RemoteExportState.Completed ? ExportId : null,
                Message
            );
    }

    private static RemoteRpcException HostedCloneError(HostedGitApiException exception) =>
        exception.Error is HostedGitError.Unavailable or HostedGitError.RequestFailed
            ? new RemoteRpcException(RemoteErrorCodes.InternalError, exception.Message)
            : new RemoteRpcException(RemoteErrorCodes.InvalidParams, exception.Message);

    private static string NormalizePath(string path) => Path.GetFullPath(path);

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public Task<IReadOnlyList<AgentTimelineEvent>> LoadTimelineAsync(
        string projectFile,
        Guid threadId,
        CancellationToken cancellationToken
    ) => _agents.LoadTimelineAsync(projectFile, threadId, cancellationToken);

    public Task<AgentThreadObservation> ObserveThreadAsync(
        string projectFile,
        Guid threadId,
        Action<AgentTimelineEvent> observer,
        Action<AgentThreadRewound>? onRewound,
        CancellationToken cancellationToken
    ) => _agents.ObserveThreadAsync(projectFile, threadId, observer, onRewound, cancellationToken);

    // Loads the project as an agent's open_project does while the window shows another one: in the background, so the
    // window, its tabs and the last opened project stay as they are. A project the window shows nothing of is loaded in
    // the background too; showing it is the desktop user's choice.
    public Task<RemoteLoadedProject> LoadAsync(string projectFile, CancellationToken cancellationToken) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (!File.Exists(projectFile))
                throw new RemoteRpcException(RemoteErrorCodes.ProjectFileMissing, "The project file no longer exists.");
            if (_ledger.Current is not { } window || !window.Services.Any())
                throw new RemoteRpcException(
                    RemoteErrorCodes.ProjectHostUnavailable,
                    "Beutl has no window to open the project in."
                );
            var (projects, editors) = window.Services.First();

            ProjectSession? session = projects.Sessions.Find(projectFile);
            bool joined = session is not null;
            if (session is null)
            {
                if (projects.Sessions.FindElsewhere(projectFile) is not null)
                    throw OpenElsewhere();
                session = await projects.LoadSessionInBackgroundAsync(projectFile, cancellationToken);
                if (session is null)
                {
                    // Another window can have taken it while this one waited for its turn.
                    throw projects.Sessions.FindElsewhere(projectFile) is not null
                        ? OpenElsewhere()
                        : new RemoteRpcException(
                            RemoteErrorCodes.ProjectUnreadable,
                            "Beutl could not open the project. Its window shows why."
                        );
                }
            }

            IDisposable lease = editors.ActivityOfFile(projectFile).Begin(SessionActivityKind.RemoteClient);
            Project project = session.Project;
            var scenes = project.Items.OfType<Scene>().Select(Describe).ToArray();
            string? preview = OpeningScene(project)?.Uri?.LocalPath;
            return new RemoteLoadedProject(joined, scenes, preview, lease);
        });

    // A project any window has loaded, which a phone plays (#5544).
    public Task<RemotePlaybackScene?> FindSceneAsync(
        string projectFile,
        string? scenePath,
        CancellationToken cancellationToken
    ) =>
        Dispatcher
            .UIThread.InvokeAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var (projects, _) in WindowsCurrentFirst())
                {
                    if (projects.Sessions.Find(projectFile) is not { } session)
                        continue;
                    Project project = session.Project;
                    Scene? scene = scenePath is null
                        ? OpeningScene(project)
                        : project.Items.OfType<Scene>().FirstOrDefault(item => item.Uri?.LocalPath == scenePath);
                    if (scene is null)
                        throw new RemoteRpcException(
                            RemoteErrorCodes.InvalidParams,
                            scenePath is null ? "The project has no scene." : "The project has no such scene."
                        );
                    return new RemotePlaybackScene(
                        scene,
                        scene.Uri?.LocalPath ?? "",
                        _renderServices with
                        {
                            Fonts = session.ProjectFonts,
                        },
                        _editorConfig.ToneMappingMode.Value
                    );
                }
                return (RemotePlaybackScene?)null;
            })
            .GetTask();

    public Task<T> RunWithAgentHostAsync<T>(
        string? projectFile,
        bool requireLoaded,
        Func<IAgentWorkspaceHost, IEditorContext?, Task<T>> action,
        CancellationToken cancellationToken
    ) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var windows = WindowsCurrentFirst();
            foreach (var (projects, editors) in windows)
            {
                if (
                    projectFile is null
                    || editors.AgentWorkspaceHost is not { } host
                    || projects.Sessions.Find(projectFile) is not { } session
                )
                    continue;
                IEditorContext? editor = AgentRequestEditor.EditorsOf(editors, session.Project).FirstOrDefault();
                return await action(host, editor);
            }
            if (requireLoaded && projectFile is not null)
                throw new RemoteRpcException(
                    RemoteErrorCodes.ProjectNotOpen,
                    "The project is not loaded. Open it with projects/open first."
                );
            if (
                windows.Select(window => window.Editors.AgentWorkspaceHost).FirstOrDefault(host => host is not null)
                is not { } any
            )
                throw new RemoteRpcException(
                    RemoteErrorCodes.ProjectHostUnavailable,
                    "Beutl has no window to run agents in."
                );
            return await action(any, null);
        });

    private static RemoteRpcException OpenElsewhere() =>
        new(RemoteErrorCodes.ProjectOpenElsewhere, "Another Beutl window has the project. Close it there first.");

    // The services of the windows, the current window first, then the others.
    private IEnumerable<(ProjectService Projects, EditorService Editors)> WindowsCurrentFirst() =>
        _ledger.Current is { } current ? current.Services.Concat(_ledger.GetServicesOfOthers(current)) : [];

    // The scene the project opens on: the one saved as selected, or else its first.
    private static Scene? OpeningScene(Project project) =>
        ProjectViewState.FindSelectedScene(project) as Scene ?? project.Items.OfType<Scene>().FirstOrDefault();

    private static RemoteSceneInfo Describe(Scene scene)
    {
        Rational rate = scene.FrameRate.Value;
        return new RemoteSceneInfo(
            scene.Uri?.LocalPath ?? "",
            scene.Name.Value,
            scene.FrameSize.Value.Width,
            scene.FrameSize.Value.Height,
            RemoteProjectCatalog.RateText(rate),
            scene.Duration.Value.ToSeconds()
        );
    }

    // The recent list and the loaded projects belong to the UI thread.
    private static Task<T> OnUIThreadAsync<T>(Func<T> read) =>
        Dispatcher.UIThread.CheckAccess() ? Task.FromResult(read()) : Dispatcher.UIThread.InvokeAsync(read).GetTask();

    private void OnListChanged(object? sender, NotifyCollectionChangedEventArgs e) => Changed?.Invoke(null);

    private void OnProjectsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // A window removes a project from the list before it disposes it.
        foreach (Project project in e.OldItems?.OfType<Project>() ?? [])
            ProjectUnloaded?.Invoke(project);
        Changed?.Invoke(null);
    }

    private void OnThreadActivityChanged(string projectFile, Guid threadId) => Changed?.Invoke(projectFile);

    private void OnProjectChanged(string projectFile) => Changed?.Invoke(projectFile);

    public void Dispose()
    {
        _view.RecentProjects.CollectionChanged -= OnListChanged;
        _app.Projects.CollectionChanged -= OnProjectsChanged;
        _agents.ThreadActivityChanged -= OnThreadActivityChanged;
        _agents.ThreadsChanged -= OnProjectChanged;
        _ledger.ThumbnailSaved -= OnProjectChanged;
    }
}
