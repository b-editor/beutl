using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;
using Beutl.Services.OtherComputers;
using Beutl.Services.ProjectSync;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// Lets the Beutl mobile app control this desktop (#5521). While an account is signed in, the desktop keeps a socket
// to the account's relay on Beutl Web; a phone it does not know is asked about in a notification and in the Account
// settings when control from a phone is on. The methods phones call are added on top of this channel by later work;
// see docs/remote-control/README.md. The same channel connects the account's computers (RemoteComputers).
internal sealed class RemoteControlService : IAsyncDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<RemoteControlService>();
    private readonly BeutlApiApplication _api;
    private readonly INotificationService _notifications;
    private readonly IDisposable _userSubscription;
    private readonly object _gate = new();
    private readonly Dictionary<RemotePublicKey, CancellationTokenSource> _prompts = [];
    private readonly ConcurrentDictionary<RemoteSession, ApprovedSession> _sessionAccounts = new();
    // The account whose relay was started: sessions accepted by it belong to this account, not whichever account the
    // desktop happens to be switching to while the connection is still closing.
    private string? _hostAccount;
    private Task _update = Task.CompletedTask;
    // The account the host runs for, or null while it is stopped.
    private string? _runningFor;
    private bool _disposed;
    private readonly IRemoteProjectSources? _projectSources;
    // For the projects of the other computers and what is kept the same with them.
    private readonly ComputerConnections? _projectConnections;
    // The other computers that have a project of this one open.
    private readonly ProjectVisits? _visits;

    public RemoteControlService(BeutlApiApplication api, INotificationService notifications, IRemoteProjectSources? projects)
        : this(api, notifications, projects, null)
    {
    }

    // exports is what exports for other computers are made with; without it, this computer makes none. projectSync is the same for
    // projects that are kept the same on other computers, and gets the hashes of the files here.
    public RemoteControlService(BeutlApiApplication api, INotificationService notifications, IRemoteProjectSources? projects,
        IRemoteFileOfferSource? files, ComputerExportServices? exports = null, Func<ContentHashes, ProjectSyncServices>? projectSync = null)
        : this(api, notifications, HomeLayout.GetPath(HomeLayout.RemoteControl), projects, files,
            contentsDirectory: HomeLayout.GetPath(HomeLayout.RemoteContents), exports: exports,
            hashFile: HomeLayout.GetPath(HomeLayout.ContentHashes), projectSync: projectSync)
    {
    }

    // Takes ownership of projects, which serves the project list to phones; without it phones get no methods.
    // connectRelay stands in for Beutl Web's relay in tests, which can also change what the host is made with.
    internal RemoteControlService(BeutlApiApplication api, INotificationService notifications, string directory,
        IRemoteProjectSources? projects = null, IRemoteFileOfferSource? files = null,
        Func<RemotePublicKey, CancellationToken, Task<WebSocket>>? connectRelay = null, string? contentsDirectory = null,
        ComputerExportServices? exports = null, string? hashFile = null, Action<RemoteDesktopHostOptions>? configureHost = null,
        Func<ContentHashes, ProjectSyncServices>? projectSync = null, TimeSpan? threadBatchDelay = null)
    {
        _api = api;
        _notifications = notifications;
        _projectSources = projects;
        if (projects is not null)
        {
            Projects = new RemoteProjectCatalog(projects);
            Methods.Add(RemoteProjectMethods.Capability, RemoteProjectMethods.List,
                (_, cancellationToken) => Projects.ListAsync(cancellationToken));
            Methods.Add<RemoteThumbnailParams, RemoteThumbnail>(RemoteProjectMethods.Capability, RemoteProjectMethods.Thumbnail,
                (_, parameters, cancellationToken) => Projects.GetThumbnailAsync(parameters, cancellationToken));
            Projects.Changed += change => Methods.Notify(RemoteProjectMethods.Capability, RemoteProjectMethods.Changed, change);
            if (projects is IRemoteProjectCreator creator)
            {
                const string createCapability = RemoteProjectCreateMethods.Capability;
                Methods.Add(createCapability, RemoteProjectCreateMethods.Templates,
                    async (_, cancellationToken) => new RemoteProjectTemplates(
                        await creator.ListTemplatesAsync(cancellationToken).ConfigureAwait(false)));
                Methods.Add<RemoteProjectCreateParams, RemoteProjectCreated>(createCapability, RemoteProjectCreateMethods.Create,
                    async (_, parameters, cancellationToken) =>
                    {
                        string file = await creator.CreateProjectAsync(parameters.TemplateId, parameters.Name, cancellationToken)
                            .ConfigureAwait(false);
                        RemoteProject project = await Projects.DescribeAsync(file, cancellationToken).ConfigureAwait(false);
                        return new RemoteProjectCreated(project);
                    });
            }
            if (projects is IRemoteProjectLoader loader)
            {
                Opener = new RemoteProjectOpener(loader, Projects, projects as IRemoteHostedRepositoryLoader);
                _visits = new ProjectVisits(_notifications, key => Computers!.GetName(key), CloseProjectAsync);
                Methods.Add<RemoteProjectOpenParams, RemoteProjectOpened>(RemoteProjectMethods.Capability, RemoteProjectMethods.Open,
                    async (session, parameters, cancellationToken) =>
                    {
                        RemoteProjectOpened opened = await Opener.OpenAsync(session, parameters, cancellationToken).ConfigureAwait(false);
                        if (Store!.IsLinked(session.Peer)) _visits.Begin(session, opened.Project);
                        return opened;
                    });
                Methods.Add<RemoteProjectCloseParams, object?>(RemoteProjectMethods.Capability, RemoteProjectMethods.Close,
                    async (session, parameters, _) =>
                    {
                        _visits.End(session, parameters.Id);
                        await CloseProjectAsync(session, parameters.Id).ConfigureAwait(false);
                        return null;
                    });
                if (projects is IRemoteSceneSource scenes)
                {
                    Playbacks = new RemotePlaybacks(scenes, Projects, AcceptDataChannel);
                    Playbacks.Register(Methods);
                    Timelines = new RemoteTimelines(scenes, Projects, Playbacks.ScenePathOf);
                    Timelines.Register(Methods);
                }
                if (projects is IRemoteHostedRepositorySource hosted
                    && projects is IRemoteHostedRepositoryLoader hostedLoader)
                {
                    const string hostedCapability = RemoteHostedRepositoryMethods.Capability;
                    Methods.Add(hostedCapability, RemoteHostedRepositoryMethods.List,
                        async (session, cancellationToken) =>
                        {
                            ApprovedSession approved = EnsureSessionAccount(session);
                            IReadOnlyList<RemoteHostedRepository> repositories = await hosted
                                .ListHostedRepositoriesAsync(approved.User, cancellationToken).ConfigureAwait(false);
                            EnsureSessionAccount(session);
                            return new RemoteHostedRepositories(repositories);
                        });
                    Methods.Add<RemoteHostedRepositoryOpenParams, RemoteProjectOpened>(
                        hostedCapability, RemoteHostedRepositoryMethods.Open,
                        (session, parameters, cancellationToken) =>
                        {
                            ApprovedSession approved = EnsureSessionAccount(session);
                            return Opener.OpenHostedAsync(session, parameters, approved.User, cancellationToken);
                        });
                }
            }
            if (projects is IRemoteThreadSource threads)
            {
                Threads = new RemoteThreadStreams(threads, projects, Projects, threadBatchDelay);
                const string capability = RemoteThreadMethods.Capability;
                Methods.Add<RemoteThreadListParams, RemoteThreadList>(capability, RemoteThreadMethods.List, Threads.ListAsync);
                Methods.Add<RemoteThreadHistoryParams, RemoteThreadHistory>(capability, RemoteThreadMethods.History, Threads.HistoryAsync);
                Methods.AddCapability(RemoteThreadMethods.PagingCapability);
                Methods.AddCapability(RemoteThreadMethods.RewindCapability);
                Methods.Add<RemoteThreadParams, RemoteThreadSubscribed>(capability, RemoteThreadMethods.Subscribe,
                    (session, parameters, cancellationToken) => Threads.SubscribeAsync(session, parameters, cancellationToken));
                Methods.Add<RemoteThreadParams, object?>(capability, RemoteThreadMethods.Unsubscribe,
                    (session, parameters, _) => Threads.UnsubscribeAsync(session, parameters));
                Methods.Add<RemoteToolOutputParams, RemoteToolOutput>(capability, RemoteThreadMethods.ToolOutput,
                    (_, parameters, cancellationToken) => Threads.ToolOutputAsync(parameters, cancellationToken));
                if (projects is IRemoteAgentHosts hosts)
                {
                    ThreadActions = new RemoteThreadActions(hosts, Projects);
                    const string write = RemoteThreadWriteMethods.Capability;
                    Methods.Add(write, RemoteThreadWriteMethods.Providers,
                        (_, cancellationToken) => ThreadActions.ProvidersAsync(cancellationToken));
                    Methods.Add<RemoteThreadCreateParams, RemoteThreadCreated>(write, RemoteThreadWriteMethods.Create,
                        (_, parameters, cancellationToken) => ThreadActions.CreateAsync(parameters, cancellationToken));
                    Methods.Add<RemoteThreadSendParams, RemoteThreadSent>(write, RemoteThreadWriteMethods.Send,
                        (session, parameters, cancellationToken) => ThreadActions.SendAsync(session, parameters, cancellationToken));
                    Methods.Add<RemotePermissionResponseParams, object?>(write, RemoteThreadWriteMethods.RespondPermission,
                        (_, parameters, cancellationToken) => ThreadActions.RespondPermissionAsync(parameters, cancellationToken));
                    Methods.Add<RemoteQuestionAnswerParams, object?>(write, RemoteThreadWriteMethods.AnswerQuestion,
                        (_, parameters, cancellationToken) => ThreadActions.AnswerQuestionAsync(parameters, cancellationToken));
                    Methods.Add<RemoteThreadParams, object?>(write, RemoteThreadWriteMethods.CancelTurn,
                        (_, parameters, cancellationToken) => ThreadActions.CancelTurnAsync(parameters, cancellationToken));
                    Methods.Add<RemoteSurfaceResponseParams, object?>(RemoteThreadWriteMethods.SurfaceCapability,
                        RemoteThreadWriteMethods.RespondSurface,
                        (_, parameters, cancellationToken) => ThreadActions.RespondSurfaceAsync(parameters, cancellationToken));
                    Methods.AddForComputers<RemoteThreadEditParams, RemoteThreadSummary>(RemoteThreadWriteMethods.EditCapability, RemoteThreadWriteMethods.Edit,
                        (_, parameters, cancellationToken) => ThreadActions.EditAsync(parameters, cancellationToken));
                    Methods.AddForComputers<RemoteThreadParams, object?>(RemoteThreadWriteMethods.EditCapability, RemoteThreadWriteMethods.Delete,
                        (_, parameters, cancellationToken) => ThreadActions.DeleteAsync(parameters, cancellationToken));
                    Methods.AddForComputers<RemoteThreadBackgroundStopParams, RemoteBackgroundStopResult>(RemoteThreadWriteMethods.BackgroundCapability,
                        RemoteThreadWriteMethods.StopBackgroundTask,
                        (_, parameters, cancellationToken) => ThreadActions.StopBackgroundTaskAsync(parameters, cancellationToken));
                    Methods.AddCapability(RemoteThreadWriteMethods.FrameCapability);
                    Methods.AddCapability(RemoteThreadWriteMethods.FilesCapability);
                }
            }
            if (projects is IRemoteExportHost exportHost)
            {
                Exports = new RemoteExports(Projects, exportHost,
                    session => EnsureSessionAccount(session).ProfileId,
                    (account, change) => Methods.Notify(RemoteExportMethods.Capability, RemoteExportMethods.Changed,
                        change,
                        session => _sessionAccounts.TryGetValue(session, out ApprovedSession? approved)
                                   && approved.ProfileId == account));
                Exports.Register(Methods);
            }
        }
        Store = new RemoteDeviceStore(directory);
        try { Store.SetAccount(_api.AuthenticatedUser.Value?.Profile.Id); }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            _logger.LogWarning(ex, "Could not save the remote control account.");
        }
        var contents = new RemoteContentStore(contentsDirectory ?? Path.Combine(directory, "contents"));
        // A project that is used now and then finds its media here, and one that is not used any more does not fill the drive.
        _ = Task.Run(() => contents.Prune(TimeSpan.FromDays(30)));
        var options = new RemoteDesktopHostOptions
        {
            ConnectRelay = connectRelay ?? ((key, cancellationToken) => _api.ConnectRemoteRelayAsync(
                new RemoteRelayDevice(RemoteRelayPeer.HostRole, key.Value, DeviceName, Platform, BeutlApplication.Version),
                cancellationToken)),
            Info = new RemotePeerInfo("Beutl", BeutlApplication.Version),
            Capabilities = Methods.Capabilities,
            ComputerCapabilities = Methods.ComputerCapabilities,
            SessionInitialized = AttachSession,
            Contents = contents,
            Peers = new WebRtcPeers(),
            OnError = ex => _logger.LogWarning(ex, "Remote control connection failed."),
        };
        configureHost?.Invoke(options);
        Host = new RemoteDesktopHost(Store, options);
        Host.ApprovalRequested += OnApprovalRequested;
        Computers = new RemoteComputers(_api, Host, Store, _notifications);
        var hashes = new ContentHashes(hashFile ?? Path.Combine(directory, "content-hashes.json"));
        if (exports is not null)
        {
            ComputerExportHost = new ComputerExportHost(Host, Store, contents, Path.Combine(directory, "computer-exports"), exports, Computers.GetName,
                (computer, export) => Methods.Notify(RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.Changed, export,
                    session => session.Peer.Equals(computer)),
                projects is IRemoteProjectLoader and IRemoteSceneSource ? new HostedScenes(Projects!, (IRemoteProjectLoader)projects, (IRemoteSceneSource)projects) : null);
            ComputerExportHost.Register(Methods);
            SentExports = new SentExports(Host, Store, Path.Combine(directory, "sent-exports"), hashes, exports, _notifications);
        }
        if (projectSync is not null && Projects is { } catalog)
        {
            _projectConnections = new ComputerConnections(
                Host, [.. ProjectSynchronizer.ConnectionCapabilities, RemoteProjectMethods.Capability],
                (computer, method, parameters) => OtherProjects?.Hear(computer, method, parameters));
            OtherProjects = new OtherProjects(
                Host, Store, _projectConnections, Computers.GetComputers, Path.Combine(directory, "projects-elsewhere"), _api.CreateRelayServersAsync);
            Synchronizer = new ProjectSynchronizer(Host, Store, _projectConnections, Path.Combine(directory, "projects"), projectSync(hashes));
            Synchronizer.Register(Methods, catalog.GetFileAsync);
            ProjectOverview = new ProjectSyncOverview(Synchronizer, OtherProjects);
            Computers.Changed += (_, _) => ProjectOverview.Refresh();
        }
        Store.Changed += (_, _) => Update();
        _userSubscription = _api.AuthenticatedUser.Subscribe(_ => Update());
        IRemoteFileOfferSource? offerSource = files ?? projects as IRemoteFileOfferSource;
        if (offerSource is not null)
        {
            Files = new RemoteFiles(_api, Path.Combine(directory, "files"), offerSource,
                session => EnsureSessionAccount(session).User);
            Files.Register(Methods);
            if (Projects is not null)
                new RemoteMaterials(Projects, Files, session => EnsureSessionAccount(session).ProfileId).Register(Methods);
        }
    }

    // Leaving the project ends the playback of it as well.
    private async Task CloseProjectAsync(RemoteSession session, string project)
    {
        if (Playbacks is not null)
            await Playbacks.CloseProjectAsync(session, project).ConfigureAwait(false);
        if (Timelines is not null)
            await Timelines.CloseProjectAsync(session, project).ConfigureAwait(false);
        if (Opener is not null)
            await Opener.CloseAsync(session, new RemoteProjectCloseParams(project)).ConfigureAwait(false);
    }

    public RemoteDeviceStore Store { get; }

    // The methods phones may call, by capability.
    internal RemoteMethods Methods { get; } = new();

    internal RemoteProjectCatalog? Projects { get; }

    internal RemoteProjectOpener? Opener { get; }

    internal RemoteThreadStreams? Threads { get; }

    internal RemoteThreadActions? ThreadActions { get; }

    internal RemotePlaybacks? Playbacks { get; }

    internal RemoteTimelines? Timelines { get; }

    internal RemoteFiles? Files { get; }

    internal RemoteExports? Exports { get; }

    // The exports that this computer makes for others.
    internal ComputerExportHost? ComputerExportHost { get; }

    // Those that others make for this one.
    internal SentExports? SentExports { get; }

    // The projects that the linked computers list.
    internal OtherProjects? OtherProjects { get; }

    // Keeps projects the same with other computers.
    internal ProjectSynchronizer? Synchronizer { get; }

    // What the windows show of both.
    internal ProjectSyncOverview? ProjectOverview { get; }

    public RemoteDesktopHost Host { get; }

    internal RemoteComputers Computers { get; }

    public bool IsSignedIn => _api.AuthenticatedUser.Value is not null;

    private sealed record ApprovedSession(string ProfileId, AuthenticatedUser? User);

    private void AttachSession(RemoteSession session)
    {
        AuthenticatedUser? currentUser = _api.AuthenticatedUser.Value;
        string current = currentUser?.Profile.Id ?? string.Empty;
        string accepted;
        lock (_gate)
            accepted = _hostAccount ?? string.Empty;
        if (accepted != current)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                "The desktop account changed. Reconnect to this desktop.");
        session.Closed += (_, _) => _sessionAccounts.TryRemove(session, out _);
        _sessionAccounts[session] = new ApprovedSession(accepted, currentUser);
        if (session.IsClosed) _sessionAccounts.TryRemove(session, out _);
        Methods.Attach(session);
    }

    // The hosted methods read the current account's repositories, so a session approved for an earlier account must not
    // use them while the account change is stopping the old host.
    private ApprovedSession EnsureSessionAccount(RemoteSession session)
    {
        AuthenticatedUser? currentUser = _api.AuthenticatedUser.Value;
        string current = currentUser?.Profile.Id ?? string.Empty;
        if (!_sessionAccounts.TryGetValue(session, out ApprovedSession? approved)
            || approved.ProfileId != current || !ReferenceEquals(approved.User, currentUser))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                "The desktop account changed. Reconnect to this desktop.");
        return approved;
    }

    // Completes when the host has followed the last change of the setting or the account.
    internal Task UpdateCompletion { get { lock (_gate) return _update; } }

    // The name phones show for this desktop.
    internal static string DeviceName => Environment.MachineName;

    internal static string Platform
        => OperatingSystem.IsMacOS() ? $"macOS {Environment.OSVersion.Version}"
            : OperatingSystem.IsWindows() ? $"Windows {Environment.OSVersion.Version}"
            : RuntimeInformation.OSDescription;

    // The first 16 characters of the key fingerprint, in groups of four, for a person to compare.
    internal static string ShortFingerprint(RemotePublicKey key)
        => string.Join(' ', key.Fingerprint[..16].Chunk(4).Select(chunk => new string(chunk)));

    // The name a phone is shown by; one that gave none is an unknown device.
    internal static string PhoneName(string name)
        => RemoteLabel.Clean(name) is { Length: > 0 } label ? label : SettingsStrings.RemoteControl_UnknownDevice;

    public void SetAllowControl(bool value)
    {
        try { Store.SetAllowControl(value); }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex)) { ReportSaveFailure(ex); }
    }

    // The preview's DataChannel, when a phone moves its session there: the Mobile Preview tab's, or a phone's own stream.
    public void AcceptDataChannel(IRemoteTransport transport) => _ = Host.AcceptAsync(transport);

    public void Approve(RemotePublicKey key)
    {
        try
        {
            Host.Approve(key);
            DismissPrompt(key);
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex)) { ReportSaveFailure(ex); }
    }

    public void Deny(RemotePublicKey key)
    {
        try
        {
            Host.Deny(key);
            DismissPrompt(key);
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex)) { ReportSaveFailure(ex); }
    }

    public async Task RevokeAsync(RemotePublicKey key)
    {
        try { await Host.RevokeAsync(key).ConfigureAwait(false); }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex)) { ReportSaveFailure(ex); }
    }

    private void ReportSaveFailure(Exception exception)
    {
        _logger.LogWarning(exception, "Could not save remote control settings.");
        _notifications.ShowWarning(SettingsStrings.RemoteControl, SettingsStrings.RemoteControl_SaveFailed);
    }

    private void Update()
    {
        string? profile = _api.AuthenticatedUser.Value?.Profile.Id;
        bool leavesAccount;
        lock (_gate) leavesAccount = _runningFor is not null && _runningFor != profile;
        if (leavesAccount)
        {
            // The store takes on the new account next, and must not get a phone that asked in the one before.
            Host.DropPending();
            DismissAllPrompts();
        }
        try { Store.SetAccount(profile); }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            _logger.LogWarning(ex, "Could not save the remote control account.");
            _notifications.ShowWarning(SettingsStrings.RemoteControl, SettingsStrings.RemoteControl_SaveFailed);
        }
        lock (_gate)
        {
            if (_disposed) return;
            string? account = profile;
            bool allowControl = Store.AllowControl;
            // Another account's phones must not keep their sessions, so a change of account stops before it starts.
            bool wasRunning = _runningFor is not null;
            bool restart = _runningFor is not null && account != _runningFor;
            _runningFor = account;
            if (restart || !allowControl)
                Exports?.CancelRunningExports();
            // One change at a time, in order: a stop still in progress must finish before the next start.
            _update = _update.ContinueWith(async _ =>
            {
                if (restart || account is null)
                {
                    await Host.StopAsync().ConfigureAwait(false);
                    lock (_gate)
                        _hostAccount = null;
                    DismissAllPrompts();
                }
                if (account is null) return;
                if (!wasRunning || restart)
                {
                    lock (_gate)
                        _hostAccount = account;
                    Host.Start(allowControl);
                }
                else await Host.SetControlAllowedAsync(allowControl).ConfigureAwait(false);
                if (!allowControl) DismissAllPrompts();
            }, TaskScheduler.Default).Unwrap();
        }
    }

    private void OnApprovalRequested(object? sender, RemoteApprovalRequest request)
    {
        var dismiss = new CancellationTokenSource();
        // Read before the source is published: an answer elsewhere disposes it.
        CancellationToken dismissed = dismiss.Token;
        lock (_gate)
        {
            if (_disposed || _prompts.ContainsKey(request.Key)) return;
            _prompts[request.Key] = dismiss;
        }
        _notifications.Show(new Notification(
            // Beutl Web gives the name, so it stays out of the text with the key.
            string.Format(SettingsStrings.RemoteControl_ApprovalTitle, PhoneName(request.Name)),
            string.Format(SettingsStrings.RemoteControl_ApprovalMessage, ShortFingerprint(request.Key)),
            NotificationType.Warning,
            // The phone keeps asking until the user answers here or in the Account settings.
            Expiration: Timeout.InfiniteTimeSpan,
            Actions:
            [
                new NotificationAction(SettingsStrings.RemoteControl_Allow, () => Approve(request.Key)),
                new NotificationAction(SettingsStrings.RemoteControl_Deny, () => Deny(request.Key)),
            ])
        {
            CancellationToken = dismissed
        });
    }

    private void DismissPrompt(RemotePublicKey key)
    {
        CancellationTokenSource? dismiss;
        lock (_gate) _prompts.Remove(key, out dismiss);
        dismiss?.Cancel();
        dismiss?.Dispose();
    }

    private void DismissAllPrompts()
    {
        CancellationTokenSource[] prompts;
        lock (_gate)
        {
            prompts = [.. _prompts.Values];
            _prompts.Clear();
        }
        foreach (var dismiss in prompts)
        {
            dismiss.Cancel();
            dismiss.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task update;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            update = _update;
        }
        _userSubscription.Dispose();
        Computers.Dispose();
        _visits?.Dispose();
        try { await update.ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning(ex, "Remote control did not stop cleanly."); }
        if (ProjectOverview is not null) await ProjectOverview.DisposeAsync().ConfigureAwait(false);
        if (Synchronizer is not null) await Synchronizer.DisposeAsync().ConfigureAwait(false);
        if (OtherProjects is not null) await OtherProjects.DisposeAsync().ConfigureAwait(false);
        if (_projectConnections is not null) await _projectConnections.DisposeAsync().ConfigureAwait(false);
        if (SentExports is not null) await SentExports.DisposeAsync().ConfigureAwait(false);
        if (ComputerExportHost is not null) await ComputerExportHost.DisposeAsync().ConfigureAwait(false);
        await Host.DisposeAsync().ConfigureAwait(false);
        if (Playbacks is not null) await Playbacks.DisposeAsync().ConfigureAwait(false);
        if (Timelines is not null) await Timelines.DisposeAsync().ConfigureAwait(false);
        Files?.Dispose();
        DismissAllPrompts();
        Projects?.Dispose();
        (_projectSources as IDisposable)?.Dispose();
    }
}
