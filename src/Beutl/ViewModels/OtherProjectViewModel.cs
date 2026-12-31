using System.Reactive.Subjects;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Logging;
using Beutl.RemoteControl;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.Services.OtherComputers;
using Beutl.Services.ProjectSync;
using Beutl.ViewModels.Export;
using FluentIcons.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

// What the bar above the picture says. IsCaution is set while the other computer is not there.
internal sealed record OtherProjectNotice(string Text, Icon? Icon = null, bool IsCaution = false, string? ActionText = null, Action? Action = null)
{
    public bool HasIcon => Icon is not null;

    public Icon ShownIcon => Icon ?? default;

    public bool HasAction => Action is not null;
}

// A project on another computer, which the window shows in place of an editor: the conversations with its agents, its picture and its
// timeline. On the UI thread.
internal sealed class OtherProjectViewModel : IAsyncDisposable
{
    // Several changes that come together are looked at once.
    private static readonly TimeSpan s_refreshDelay = TimeSpan.FromMilliseconds(300);

    private readonly ILogger _logger = Log.CreateLogger<OtherProjectViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly CancellationTokenSource _closing = new();
    private readonly OtherProjectSession _session;
    private readonly OtherProjects _projects;
    private readonly ProjectSyncCommands _commands;
    private readonly IServiceProvider _services;
    private readonly string _home;
    private readonly OtherProjectEditor _editor;
    private readonly Subject<Unit> _changes = new();
    private OtherProjectAgentHost? _agentHost;
    // The agents are asked for one after the other, as when the connection was lost again meanwhile. The tab waits for the other computer
    // until then.
    private Task _beginning = Task.CompletedTask;
    private AgentTabViewModel? _nextTab;
    private string? _pictureVersion;
    private bool _reloadAgents;

    // editors and services are those of the window.
    public OtherProjectViewModel(
        OtherComputer computer, RemoteProject project, ProjectSyncCommands commands, EditorService editors, IServiceProvider services)
    {
        _projects = commands.Overview.Others;
        _session = _projects.CreateSession(computer, project);
        _commands = commands;
        _services = services;
        _home = _projects.GetFolder(computer.Key);
        _editor = new OtherProjectEditor(editors, services);
        Timeline = new TimelineTabViewModel(_editor);
        FileName = new ReactivePropertySlim<string>(GetFileName(project)).DisposeWith(_disposables);
        State = new ReactivePropertySlim<OtherProjectState>().DisposeWith(_disposables);
        Playback = new OtherProjectPlayback(
            _editor, _projects.CreatePlayer(_session), ComputerName, State.Select(static state => state == OtherProjectState.Open),
            services.GetRequiredService<GlobalConfiguration>().EditorConfig, services.GetService<RuntimeComponentManager>(),
            services.GetService<RemoteControlService>()?.SentExports is null ? null : InstallFFmpegThereAsync);
        Notice = new ReactivePropertySlim<OtherProjectNotice?>().DisposeWith(_disposables);
        Picture = new ReactivePropertySlim<Bitmap?>().DisposeWith(_disposables);
        Agents = new ReactivePropertySlim<AgentTabViewModel?>().DisposeWith(_disposables);
        ExportPanel = new ReactivePropertySlim<ExportPanelViewModel?>().DisposeWith(_disposables);
        IsOpened = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        IsOpening = IsOpened.CombineLatest(State, static (opened, state) => !opened && state is OtherProjectState.Opening or OtherProjectState.Open)
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        HasFailed = IsOpened.CombineLatest(State, static (opened, state) => !opened && state is not (OtherProjectState.Opening or OtherProjectState.Open))
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        Dock = new Dock.OtherProjectDock(this);

        _session.StateChanged += OnStateChanged;
        _session.ProjectChanged += OnProjectChanged;
        _session.TimelineChanged += OnTimelineChanged;
        _session.Reopened += OnReopened;
        _commands.Overview.Changed += ShowState;
        Playback.Notice.Subscribe(_ => ShowState()).DisposeWith(_disposables);
        _changes.Throttle(s_refreshDelay).ObserveOnUIDispatcher().Subscribe(async _ => await RefreshAsync()).DisposeWith(_disposables);
        ShowState();
        _ = LoadPictureAsync();
        _session.Open();
    }

    public RemotePublicKey Computer => _session.Computer;

    public bool IsProject(RemotePublicKey computer, string id) => Computer.Equals(computer) && _session.Project.Id == id;

    public void Open() => _session.Open();

    public string ComputerName => _session.ComputerName;

    public string OpeningText => string.Format(SyncStrings.Opening, _session.Project.Name);

    public ReactivePropertySlim<string> FileName { get; }

    public ReactivePropertySlim<OtherProjectState> State { get; }

    // The project has been open at least once, so there is something to look at while the other computer is away.
    public ReactivePropertySlim<bool> IsOpened { get; }

    public ReadOnlyReactivePropertySlim<bool> IsOpening { get; }

    // It is not open, and does not get so by itself in a moment.
    public ReadOnlyReactivePropertySlim<bool> HasFailed { get; }

    public ReactivePropertySlim<OtherProjectNotice?> Notice { get; }

    // The one that the lists show, for as long as there is no frame of the scene (Playback).
    public ReactivePropertySlim<Bitmap?> Picture { get; }

    // Null until the other computer has told of its agents.
    public ReactivePropertySlim<AgentTabViewModel?> Agents { get; }

    // What the export button of the title bar opens. Null until the project has been open.
    public ReactivePropertySlim<ExportPanelViewModel?> ExportPanel { get; }

    public TimelineTabViewModel Timeline { get; }

    public OtherProjectPlayback Playback { get; }

    public Dock.OtherProjectDock Dock { get; }

    private void Post(Action action)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing.IsCancellationRequested) action();
        });
    }

    // ---- the other computer

    private void OnStateChanged() => Post(ShowState);

    private void ShowState()
    {
        if (_closing.IsCancellationRequested) return;

        State.Value = _session.State;
        Notice.Value = State.Value switch
        {
            OtherProjectState.Open when _commands.Overview.IsPreparing(Key) => new OtherProjectNotice(
                ProjectSyncText.Preparing.Text, ActionText: Strings.Cancel, Action: () => _commands.Overview.CancelPreparing(Key)),
            OtherProjectState.Open => Playback.Notice.Value ?? new OtherProjectNotice(
                SyncStrings.ViewOnly, ActionText: SyncStrings.EditHere, Action: () => _ = _commands.OpenAsync(Computer, _session.Project)),
            OtherProjectState.Opening or OtherProjectState.Reconnecting => new OtherProjectNotice(
                string.Format(SyncStrings.Reconnecting, ComputerName), FluentIcons.Common.Icon.ArrowSync, IsCaution: true),
            OtherProjectState.Offline => new OtherProjectNotice(
                IsOpened.Value ? string.Format(SyncStrings.Offline_Last, ComputerName) : string.Format(SyncStrings.Offline, ComputerName),
                FluentIcons.Common.Icon.PlugDisconnected, IsCaution: true),
            OtherProjectState.Ended => new OtherProjectNotice(
                string.Format(SyncStrings.Ended, ComputerName), FluentIcons.Common.Icon.PlugDisconnected, IsCaution: true, SyncStrings.OpenAgain, _session.Open),
            _ => new OtherProjectNotice(
                DescribeFailure(), FluentIcons.Common.Icon.Warning, IsCaution: true, SyncStrings.OpenAgain, _session.Open),
        };
        if (_agentHost is not null && Agents.Value is { } agents)
        {
            _agentHost.IsReachable = State.Value == OtherProjectState.Open;
            agents.OnReachabilityChanged();
        }
    }

    private string Key => ProjectSyncOverview.GetKey(Computer, _session.Project.Id);

    // As that computer writes it, which can have another system.
    private static string GetFileName(RemoteProject project) => project.Path[(project.Path.LastIndexOfAny(['/', '\\']) + 1)..];

    private string DescribeFailure() => _session.Failure switch
    {
        RemoteComputerException { Error: RemoteComputerError.Unsupported } => string.Format(SyncStrings.There_TooOldToOpen, ComputerName, BeutlApplication.Version),
        RemoteComputerException error => ComputerExportText.Describe(error, ComputerName),
        RemoteRpcException { Code: RemoteErrorCodes.ProjectNotFound } => string.Format(SyncStrings.There_Gone, ComputerName),
        _ => string.Format(SyncStrings.There_Unreadable, ComputerName),
    };

    // ---- the project

    private void OnProjectChanged()
    {
        Post(() =>
        {
            FileName.Value = GetFileName(_session.Project);
            _ = LoadPictureAsync();
        });
        _changes.OnNext(Unit.Default);
    }

    private void OnTimelineChanged() => Post(() =>
    {
        if (_session.Timeline is { } timeline) _editor.Show(timeline);
    });

    private async Task LoadPictureAsync()
    {
        RemoteProject project = _session.Project;
        if (project.ThumbnailVersion is not { } version || version == _pictureVersion) return;

        _pictureVersion = version;
        try
        {
            if (await _projects.GetThumbnailAsync(Computer, project, _closing.Token) is not { } file)
            {
                // The next news of the project is a reason to ask again.
                if (_pictureVersion == version) _pictureVersion = null;
                return;
            }

            Bitmap picture = await Task.Run(() => new Bitmap(file), _closing.Token);
            if (_closing.IsCancellationRequested || version != _pictureVersion)
            {
                picture.Dispose();
                return;
            }

            Bitmap? before = Picture.Value;
            Picture.Value = picture;
            before?.Dispose();
            _editor.ShowPicture(file);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _logger.LogInformation(ex, "Could not show the picture of a project of another computer.");
            if (_pictureVersion == version) _pictureVersion = null;
        }
    }

    // ---- its agents

    private void OnReopened() => Post(() =>
    {
        if (_session.Opened is { } opened)
        {
            RemoteSceneInfo? scene = opened.Scenes.FirstOrDefault(scene => scene.Path == opened.PreviewScene) ?? opened.Scenes.FirstOrDefault();
            bool isAnother = scene is not null && scene.Path != _editor.Elsewhere?.Path;
            // It keeps its queue as that of the scene that shows.
            if (isAnother) CloseExportPanel();
            if (scene is not null) _editor.Show(new ExportComputer(Computer, ComputerName), opened, scene, _home);
            if (_session.Timeline is { } timeline) _editor.Show(timeline);
            if (isAnother && _services.GetService<RemoteControlService>()?.SentExports is not null) ExportPanel.Value = new ExportPanelViewModel(_editor);
        }

        IsOpened.Value = true;
        ShowState();
        // An earlier one shows when the last could not be had.
        _pictureVersion = null;
        _ = LoadPictureAsync();
        _beginning = BeginAgentsAsync(_beginning);
    });

    // As for an export there.
    private async Task<bool> InstallFFmpegThereAsync()
        => _services.GetService<RemoteControlService>()?.SentExports is { } exports
           && (await exports.InstallAsync(Computer, package: null, _closing.Token)).State == RemoteComputerExportInstallState.Installed;

    private void CloseExportPanel()
    {
        ExportPanelViewModel? panel = ExportPanel.Value;
        ExportPanel.Value = null;
        panel?.Dispose();
    }

    // What a conversation has come to meanwhile is not told on another connection, so everything is read again.
    private async Task BeginAgentsAsync(Task last)
    {
        await last.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        if (_closing.IsCancellationRequested) return;

        // Or the earlier tab would go on by itself with a turn that has ended, and with the messages that wait for it.
        _agentHost?.StopHearing();
        // Only a name for it here, which the messages are kept under that are not sent yet.
        string path = Path.Combine(_home, $"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_session.Project.Id)))[..16]}.bep");
        var runtime = new OtherProjectAgentRuntime(_session, path);
        runtime.Rewound += OnRewound;
        var host = new OtherProjectAgentHost(
            runtime, ComputerName, _services.GetRequiredService<GlobalConfiguration>().AiAgentConfig, _home,
            _services.GetService<IAgentNotificationSoundPlayer>(), _services.GetService<INotificationService>());
        AgentTabViewModel? tab = null;
        try
        {
            await runtime.LoadProvidersAsync(_closing.Token);
            tab = _nextTab = new AgentTabViewModel(host, _editor, path);
            if (Agents.Value is { } shown)
            {
                var state = new JsonObject();
                shown.WriteToJson(state);
                tab.ReadFromJson(state);
            }

            tab.IsSelected.Value = true;
            await tab.InitializeAsync();
            if (_agentHost is not null) await host.TakeOverAsync(_agentHost, path, _closing.Token);
            _closing.Token.ThrowIfCancellationRequested();
            // What is written there may not be kept yet.
            if (Agents.Value is { } before && before.SelectedThreadId == tab.SelectedThreadId) tab.Prompt = before.Prompt;
        }
        catch (Exception ex) when (ex is OtherProjectException or OperationCanceledException)
        {
            _logger.LogInformation(ex, "Another computer did not tell of its agents.");
            tab?.Dispose();
            await host.DisposeAsync();
            _reloadAgents = false;
            return;
        }
        finally
        {
            _nextTab = null;
        }

        (AgentTabViewModel? oldTab, OtherProjectAgentHost? oldHost) = (Agents.Value, _agentHost);
        (Agents.Value, _agentHost) = (tab, host);
        oldTab?.Dispose();
        if (oldHost is not null) await oldHost.DisposeAsync();
        ShowState();
        if (_reloadAgents)
        {
            _reloadAgents = false;
            if (!_closing.IsCancellationRequested)
                _beginning = BeginAgentsAsync(_beginning);
        }
    }

    // The other computer has taken a thread back, so it is read again. A rewind during the initialization of this
    // agent host waits until that initialization has ended, so two of them never run at once and several start one read.
    private void OnRewound(Guid _) => Post(RequestAgentReload);

    private void RequestAgentReload()
    {
        if (_closing.IsCancellationRequested) return;

        if (_beginning.IsCompleted)
            _beginning = BeginAgentsAsync(_beginning);
        else
            _reloadAgents = true;
    }

    // The other computer has more threads now, or other ones, or an agent has begun or ended something.
    private async Task RefreshAsync()
    {
        if (_closing.IsCancellationRequested || State.Value != OtherProjectState.Open || Agents.Value is not { } agents) return;

        await agents.RefreshThreadsAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_closing.IsCancellationRequested) return;

        await _closing.CancelAsync();
        _session.StateChanged -= OnStateChanged;
        _session.ProjectChanged -= OnProjectChanged;
        _session.TimelineChanged -= OnTimelineChanged;
        _session.Reopened -= OnReopened;
        _commands.Overview.Changed -= ShowState;
        // It would wait until the other computer is back.
        _nextTab?.Dispose();
        await _beginning.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        AgentTabViewModel? agents = Agents.Value;
        Agents.Value = null;
        agents?.Dispose();
        if (_agentHost is not null) await _agentHost.DisposeAsync();
        CloseExportPanel();
        await Playback.DisposeAsync();
        Timeline.Dispose();
        await _editor.DisposeAsync();
        Bitmap? picture = Picture.Value;
        Picture.Value = null;
        picture?.Dispose();
        await _session.DisposeAsync();
        _disposables.Dispose();
        _changes.Dispose();
    }
}
