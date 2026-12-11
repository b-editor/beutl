using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Configuration;

namespace Beutl.Services;

// The app's project list for phones: the recent projects of the start screen, the projects loaded in any window, the
// agent runtime's turns and threads, and the thumbnails.
internal sealed class AppRemoteProjectSources : IRemoteProjectSources, IDisposable
{
    private readonly BeutlApplication _app;
    private readonly ViewConfig _view;
    private readonly AgentRuntimeManager _agents;

    public AppRemoteProjectSources(BeutlApplication app, ViewConfig view, AgentRuntimeManager agents)
    {
        _app = app;
        _view = view;
        _agents = agents;
        _view.RecentProjects.CollectionChanged += OnListChanged;
        _app.Projects.CollectionChanged += OnListChanged;
        _agents.ThreadActivityChanged += OnThreadActivityChanged;
        _agents.ThreadsChanged += OnProjectChanged;
        ProjectThumbnailService.Saved += OnProjectChanged;
    }

    public event Action<string?>? Changed;

    public Task<IReadOnlyList<string>> GetRecentProjectsAsync()
        => OnUIThreadAsync<IReadOnlyList<string>>(() => [.. _view.RecentProjects]);

    public Task<IReadOnlyList<string>> GetOpenProjectsAsync()
        => OnUIThreadAsync<IReadOnlyList<string>>(() =>
            [.. _app.Projects.Select(project => project.Uri is { IsFile: true } uri ? uri.LocalPath : null).OfType<string>()]);

    public IReadOnlyList<AgentThreadActivity> GetActiveThreads() => _agents.GetActiveThreads();

    public Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(string projectFile, CancellationToken cancellationToken)
        => _agents.ListThreadsAsync(projectFile, cancellationToken);

    public string GetThumbnailPath(string projectFile) => ProjectThumbnailService.GetPath(projectFile);

    // The recent list and the loaded projects belong to the UI thread.
    private static Task<T> OnUIThreadAsync<T>(Func<T> read)
        => Dispatcher.UIThread.CheckAccess() ? Task.FromResult(read()) : Dispatcher.UIThread.InvokeAsync(read).GetTask();

    private void OnListChanged(object? sender, NotifyCollectionChangedEventArgs e) => Changed?.Invoke(null);

    private void OnThreadActivityChanged(string projectFile, Guid threadId) => Changed?.Invoke(projectFile);

    private void OnProjectChanged(string projectFile) => Changed?.Invoke(projectFile);

    public void Dispose()
    {
        _view.RecentProjects.CollectionChanged -= OnListChanged;
        _app.Projects.CollectionChanged -= OnListChanged;
        _agents.ThreadActivityChanged -= OnThreadActivityChanged;
        _agents.ThreadsChanged -= OnProjectChanged;
        ProjectThumbnailService.Saved -= OnProjectChanged;
    }
}
