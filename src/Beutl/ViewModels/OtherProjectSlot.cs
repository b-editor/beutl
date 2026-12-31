using Beutl.Logging;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.ProjectSync;
using Beutl.ViewModels.Export;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

// Where a window shows a project of another computer in place of an editor. The projects that are loaded here stay so meanwhile, and one of
// them that becomes active takes the place. services are those of the window. On the UI thread.
internal sealed class OtherProjectSlot : IAsyncDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<OtherProjectSlot>();
    private readonly ReactivePropertySlim<OtherProjectViewModel?> _current = new();
    private readonly ProjectService _projects;
    private readonly EditorService _editors;
    private readonly IServiceProvider _services;
    private readonly IDisposable _activation;
    // Those that do not show any more.
    private Task _leaving = Task.CompletedTask;

    public OtherProjectSlot(ProjectService projects, EditorService editors, IServiceProvider services)
    {
        _projects = projects;
        _editors = editors;
        _services = services;
        ExportPanel = _current.Select(static project => project?.ExportPanel ?? Observable.Return<ExportPanelViewModel?>(null)).Switch()
            .ToReadOnlyReactivePropertySlim();
        _activation = projects.Sessions.ActiveSession.Where(static session => session is not null).Subscribe(_ => Replace(null));
    }

    public IReadOnlyReactiveProperty<OtherProjectViewModel?> Current => _current;

    // Of the one that shows.
    public IReadOnlyReactiveProperty<ExportPanelViewModel?> ExportPanel { get; }

    public async Task ShowAsync(RemotePublicKey computer, RemoteProject project, ProjectSyncCommands commands)
    {
        if (commands.Overview.FindComputer(computer) is not { } known) return;

        // Also when it shows already, as another one that is still being opened would take its place.
        await _projects.PutAsideAsync(() =>
        {
            if (_current.Value is { } shown && shown.IsProject(computer, project.Id)) shown.Open();
            else Replace(new OtherProjectViewModel(known, project, commands, _editors, _services));
        });
    }

    // Leaves none. Completes once the other computer has been told.
    public Task CloseAsync()
    {
        Replace(null);
        return _leaving;
    }

    private void Replace(OtherProjectViewModel? project)
    {
        OtherProjectViewModel? before = _current.Value;
        _current.Value = project;
        if (before is not null) _leaving = Task.WhenAll(_leaving, LeaveAsync(before));
    }

    private async Task LeaveAsync(OtherProjectViewModel project)
    {
        try
        {
            await project.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A project of another computer was not left in order.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _activation.Dispose();
        await CloseAsync();
    }
}
