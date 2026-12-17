using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.PreviewStreaming;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.ViewModels.Dialogs;

namespace Beutl.Services;

// Creating projects from templates on behalf of phones (#50).
internal interface IRemoteProjectCreator
{
    Task<IReadOnlyList<RemoteProjectTemplate>> ListTemplatesAsync(CancellationToken cancellationToken);

    // Creates and opens the project on the current window, and returns the new project file's full path.
    Task<string> CreateProjectAsync(string templateId, string? name, CancellationToken cancellationToken);
}

// The app's project list for phones: the recent projects of the start screen, the projects loaded in any window, the
// agent runtime's turns and threads, and the thumbnails; the projects phones open, loaded in the background of the
// current window; and the Agent tab hosts of the windows, which run what phones do to threads.
internal sealed class AppRemoteProjectSources
    : IRemoteProjectSources, IRemoteProjectLoader, IRemoteProjectCreator, IRemoteThreadSource, IRemoteAgentHosts,
        IRemoteSceneSource, IDisposable
{
    private readonly BeutlApplication _app;
    private readonly ViewConfig _view;
    private readonly AgentRuntimeManager _agents;
    private readonly LoadedProjects _ledger;
    private readonly SceneRenderServices _renderServices;
    private readonly EditorConfig _editorConfig;
    private readonly SemaphoreSlim _projectCreation = new(1, 1);

    // renderServices: what phones' scenes are rendered with, as the preview renders: the app's fonts and decoders, and
    // its editor and proxy settings.
    public AppRemoteProjectSources(BeutlApplication app, ViewConfig view, AgentRuntimeManager agents, LoadedProjects ledger,
        SceneRenderServices renderServices, EditorConfig editorConfig)
    {
        _renderServices = renderServices;
        _editorConfig = editorConfig;
        _app = app;
        _ledger = ledger;
        _view = view;
        _agents = agents;
        _view.RecentProjects.CollectionChanged += OnListChanged;
        _app.Projects.CollectionChanged += OnProjectsChanged;
        _agents.ThreadActivityChanged += OnThreadActivityChanged;
        _agents.ThreadsChanged += OnProjectChanged;
        ProjectThumbnailService.Saved += OnProjectChanged;
    }

    public event Action<string?>? Changed;

    public event Action<Project>? ProjectUnloaded;

    public Task<IReadOnlyList<string>> GetRecentProjectsAsync()
        => OnUIThreadAsync<IReadOnlyList<string>>(() => [.. _view.RecentProjects]);

    public Task<IReadOnlyList<string>> GetOpenProjectsAsync()
        => OnUIThreadAsync<IReadOnlyList<string>>(() =>
            [.. _app.Projects.Select(project => project.Uri is { IsFile: true } uri ? uri.LocalPath : null).OfType<string>()]);

    public IReadOnlyList<AgentThreadActivity> GetActiveThreads() => _agents.GetActiveThreads();

    public Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(string projectFile, CancellationToken cancellationToken)
        => _agents.ListThreadsAsync(projectFile, cancellationToken);

    public string GetThumbnailPath(string projectFile) => ProjectThumbnailService.GetPath(projectFile);

    public async Task<IReadOnlyList<RemoteProjectTemplate>> ListTemplatesAsync(CancellationToken cancellationToken)
    {
        var templates = ProjectTemplateItem.CreateBuiltIn()
            .Select(template => ToRemoteTemplate(template, isUserTemplate: false))
            .ToList();
        IReadOnlyList<ProjectTemplateItem> userTemplates =
            await ProjectTemplateLibrary.CreateDefault().LoadAsync(cancellationToken).ConfigureAwait(false);
        templates.AddRange(userTemplates.Select(template => ToRemoteTemplate(template, isUserTemplate: true)));
        return templates;
    }

    public Task<string> CreateProjectAsync(string templateId, string? name, CancellationToken cancellationToken)
        => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_ledger.Current is not { } window || !window.Services.Any())
                throw new RemoteRpcException(RemoteErrorCodes.ProjectHostUnavailable, "Beutl has no window to create a project in.");
            var (projects, _) = window.Services.First();
            await _projectCreation.WaitAsync(cancellationToken);
            try
            {
                ProjectTemplateItem? template = ProjectTemplateItem.CreateBuiltIn()
                    .FirstOrDefault(item => item.Id == templateId);
                if (template is null)
                {
                    IReadOnlyList<ProjectTemplateItem> userTemplates =
                        await ProjectTemplateLibrary.CreateDefault().LoadAsync(cancellationToken);
                    template = userTemplates.FirstOrDefault(item => item.Id == templateId)
                        ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The project template is not available.");
                }

                // Default-name selection and creation run together here, so overlapping nameless requests pick
                // distinct folders instead of racing for the same ProjectN.
                string location = CreateNewProjectViewModel.GetDefaultLocation(_view);
                string projectName;
                if (string.IsNullOrWhiteSpace(name))
                {
                    projectName = NewDocumentValidation.UniqueName(location, "Project");
                }
                else
                {
                    projectName = name.Trim();
                    if (projectName.Length > 120 || projectName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The project name is not valid.");
                    if (Directory.Exists(Path.Combine(location, projectName)))
                        throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                            "A project folder with that name already exists.");
                }

                Project? project = template.IsUserTemplate
                    ? await projects.CreateProjectFromTemplate(template.PackagePath!, projectName, location, beforeOpening: null)
                    : await projects.CreateProject(
                        template.Width, template.Height, FrameRateText.Parse(template.FrameRate)!.Value,
                        template.SampleRate, projectName, location, beforeOpening: null, template.ChannelLayout);
                if (project?.Uri is not { IsFile: true } uri)
                    throw new RemoteRpcException(RemoteErrorCodes.InternalError, "Beutl could not create the project.");
                return uri.LocalPath;
            }
            finally
            {
                _projectCreation.Release();
            }
        });

    private static RemoteProjectTemplate ToRemoteTemplate(ProjectTemplateItem template, bool isUserTemplate)
        => new(template.Id, template.Name, template.Width, template.Height, template.FrameRate, isUserTemplate,
            template.FrameLabel);

    public Task<IReadOnlyList<AgentTimelineEvent>> LoadTimelineAsync(string projectFile, Guid threadId, CancellationToken cancellationToken)
        => _agents.LoadTimelineAsync(projectFile, threadId, cancellationToken);

    public Task<AgentThreadObservation> ObserveThreadAsync(string projectFile, Guid threadId, Action<AgentTimelineEvent> observer,
        CancellationToken cancellationToken)
        => _agents.ObserveThreadAsync(projectFile, threadId, observer, cancellationToken);

    // Loads the project as an agent's open_project does while the window shows another one: in the background, so the
    // window, its tabs and the last opened project stay as they are. A project the window shows nothing of is loaded in
    // the background too; showing it is the desktop user's choice.
    public Task<RemoteLoadedProject> LoadAsync(string projectFile, CancellationToken cancellationToken)
        => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (!File.Exists(projectFile))
                throw new RemoteRpcException(RemoteErrorCodes.ProjectFileMissing, "The project file no longer exists.");
            if (_ledger.Current is not { } window || !window.Services.Any())
                throw new RemoteRpcException(RemoteErrorCodes.ProjectHostUnavailable, "Beutl has no window to open the project in.");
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
                        : new RemoteRpcException(RemoteErrorCodes.ProjectUnreadable,
                            "Beutl could not open the project. Its window shows why.");
                }
            }

            IDisposable lease = editors.ActivityOfFile(projectFile).Begin(SessionActivityKind.RemoteClient);
            Project project = session.Project;
            var scenes = project.Items.OfType<Scene>().Select(Describe).ToArray();
            string? preview = OpeningScene(project)?.Uri?.LocalPath;
            return new RemoteLoadedProject(joined, scenes, preview, lease);
        });

    // A project any window has loaded, which a phone plays (#5544).
    public Task<RemotePlaybackScene?> FindSceneAsync(string projectFile, string? scenePath, CancellationToken cancellationToken)
        => Dispatcher.UIThread.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (projects, _) in WindowsCurrentFirst())
            {
                if (projects.Sessions.Find(projectFile) is not { } session) continue;
                Project project = session.Project;
                Scene? scene = scenePath is null
                    ? OpeningScene(project)
                    : project.Items.OfType<Scene>().FirstOrDefault(item => item.Uri?.LocalPath == scenePath);
                if (scene is null)
                    throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                        scenePath is null ? "The project has no scene." : "The project has no such scene.");
                return new RemotePlaybackScene(scene, scene.Uri?.LocalPath ?? "", _renderServices, _editorConfig.ToneMappingMode.Value);
            }
            return (RemotePlaybackScene?)null;
        }).GetTask();

    public Task<T> RunWithAgentHostAsync<T>(string? projectFile, bool requireLoaded,
        Func<IAgentWorkspaceHost, IEditorContext?, Task<T>> action, CancellationToken cancellationToken)
        => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var windows = WindowsCurrentFirst();
            foreach (var (projects, editors) in windows)
            {
                if (projectFile is null || editors.AgentWorkspaceHost is not { } host
                    || projects.Sessions.Find(projectFile) is not { } session)
                    continue;
                IEditorContext? editor = AgentRequestEditor.EditorsOf(editors, session.Project).FirstOrDefault();
                return await action(host, editor);
            }
            if (requireLoaded && projectFile is not null)
                throw new RemoteRpcException(RemoteErrorCodes.ProjectNotOpen, "The project is not loaded. Open it with projects/open first.");
            if (windows.Select(window => window.Editors.AgentWorkspaceHost).FirstOrDefault(host => host is not null) is not { } any)
                throw new RemoteRpcException(RemoteErrorCodes.ProjectHostUnavailable, "Beutl has no window to run agents in.");
            return await action(any, null);
        });

    private static RemoteRpcException OpenElsewhere()
        => new(RemoteErrorCodes.ProjectOpenElsewhere, "Another Beutl window has the project. Close it there first.");

    // The services of the windows, the current window first, then the others.
    private IEnumerable<(ProjectService Projects, EditorService Editors)> WindowsCurrentFirst()
        => _ledger.Current is { } current ? current.Services.Concat(_ledger.GetServicesOfOthers(current)) : [];

    // The scene the project opens on: the one saved as selected, or else its first.
    private static Scene? OpeningScene(Project project)
        => ProjectViewState.FindSelectedScene(project) as Scene ?? project.Items.OfType<Scene>().FirstOrDefault();

    private static RemoteSceneInfo Describe(Scene scene)
    {
        Rational rate = scene.FrameRate.Value;
        return new RemoteSceneInfo(
            scene.Uri?.LocalPath ?? "",
            scene.Name.Value,
            scene.FrameSize.Value.Width,
            scene.FrameSize.Value.Height,
            RemoteProjectCatalog.RateText(rate),
            scene.Duration.Value.ToSeconds());
    }

    // The recent list and the loaded projects belong to the UI thread.
    private static Task<T> OnUIThreadAsync<T>(Func<T> read)
        => Dispatcher.UIThread.CheckAccess() ? Task.FromResult(read()) : Dispatcher.UIThread.InvokeAsync(read).GetTask();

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
        ProjectThumbnailService.Saved -= OnProjectChanged;
    }
}
