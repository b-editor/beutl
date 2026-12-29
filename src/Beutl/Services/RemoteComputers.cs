using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RemoteControl;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;
using NuGet.Versioning;

namespace Beutl.Services;

internal enum RemoteComputerState
{
    Offline,
    Online,
    // This computer asked for the link, and the user of the other one has not answered yet.
    Waiting,
    Denied,
    // It went away before it answered.
    Unreachable,
    // It runs a Beutl that links no computers.
    Outdated,
    // It asks this computer's user for the link.
    Asking,
    // Its user has allowed the link, and this computer's user confirms the code.
    Confirming,
    // This computer's user has allowed the link, and the user of the other one has not confirmed the code yet.
    Allowed,
}

// Another computer of the account. Code is what both users compare while the link is being made.
internal sealed record RemoteComputer(
    RemotePublicKey Key, string Name, string Platform, string Version, DateTimeOffset? LastConnectedAt,
    bool IsLinked, bool IsPublished, RemoteComputerState State, string? Code = null);

// The account's other computers: which there are, which are online, and which this one is linked with. The link is made
// once, by the users of both, and lets each use the Beutl of the other (docs/remote-control/README.md, "Other computers").
// Beutl Web knows every computer that signed in, the relay those that are online, and the store those that are linked.
internal sealed class RemoteComputers : IDisposable
{
    // The first version that links computers. A device names its version when it connects; one of a build from source,
    // 1.0.0, says nothing.
    private static readonly NuGetVersion s_firstVersion = new("2.0.0-preview.25");
    private static readonly NuGetVersion s_firstRelease = new("2.0.0-0");

    private readonly ILogger _logger = Log.CreateLogger<RemoteComputers>();
    private readonly BeutlApiApplication _api;
    private readonly RemoteDesktopHost _host;
    private readonly RemoteDeviceStore _store;
    private readonly INotificationService _notifications;
    private readonly IDisposable _userSubscription;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<RemotePublicKey, Attempt> _attempts = [];
    private readonly Dictionary<RemoteLinkRequest, CancellationTokenSource> _prompts = [];
    private string? _account;
    private IReadOnlyList<RemoteDeviceResponse>? _published;
    private bool _loadFailed;
    private Task _loading = Task.CompletedTask;
    private bool _isLoading;
    private bool _loadAgain;
    // Counts the names and removals that were saved, so that a list from before one does not undo it here.
    private int _changes;
    private bool _disposed;

    public RemoteComputers(BeutlApiApplication api, RemoteDesktopHost host, RemoteDeviceStore store,
        INotificationService notifications)
    {
        _api = api;
        _host = host;
        _store = store;
        _notifications = notifications;
        _host.LinkRequestsChanged += OnLinkRequestsChanged;
        _host.PeersChanged += OnChanged;
        _store.Changed += OnChanged;
        _userSubscription = api.AuthenticatedUser.Subscribe(OnUserChanged);
    }

    // Raised on any thread when what this class tells may have changed.
    public event EventHandler? Changed;

    // The account's list has not arrived. The computers that are online or linked are known without it.
    public bool IsLoading { get { lock (_gate) return _isLoading && _published is null; } }

    public bool HasLoadFailed { get { lock (_gate) return _loadFailed && _published is null; } }

    // What the account's other devices show this computer as.
    public string OwnName
    {
        get
        {
            string? own = _host.PublicKey?.Value;
            RemoteDeviceResponse? published;
            lock (_gate) published = own is null ? null : _published?.FirstOrDefault(device => device.Key == own);
            return published?.Name ?? RemoteControlService.DeviceName;
        }
    }

    // Those that can be used or answered come first, in the order they joined the account, so that a row keeps its
    // place. Those that are only known from earlier follow, the last one that connected first.
    public IReadOnlyList<RemoteComputer> GetComputers()
    {
        string? own = _host.PublicKey?.Value;
        var online = _host.OnlinePeers.Where(peer => peer.Role == RemoteRelayPeer.HostRole)
            .DistinctBy(peer => peer.Key).ToDictionary(peer => peer.Key);
        var linked = _store.Computers.ToDictionary(computer => computer.Key);
        // When both ask at once, the code that the other computer still shows comes first.
        var requests = _host.LinkRequests.OrderByDescending(request => request.Step == RemoteLinkStep.Confirm)
            .DistinctBy(request => request.Key.Value).ToDictionary(request => request.Key.Value);
        Dictionary<string, RemoteDeviceResponse> published;
        Dictionary<string, Attempt> attempts;
        lock (_gate)
        {
            published = (_published ?? []).Where(device => device.Role == RemoteRelayPeer.HostRole)
                .DistinctBy(device => device.Key).ToDictionary(device => device.Key);
            attempts = _attempts.ToDictionary(pair => pair.Key.Value, pair => pair.Value);
        }

        var computers = new List<(RemoteComputer Computer, bool IsActive, DateTimeOffset Joined)>();
        foreach (string value in published.Keys.Union(online.Keys).Union(linked.Keys).Union(requests.Keys))
        {
            if (value == own || !RemotePublicKey.TryParse(value, out RemotePublicKey? key)) continue;
            RemoteDeviceResponse? device = published.GetValueOrDefault(value);
            RemoteRelayPeer? peer = online.GetValueOrDefault(value);
            RemoteTrustedDevice? link = linked.GetValueOrDefault(value);
            RemoteLinkRequest? request = requests.GetValueOrDefault(value);
            Attempt? attempt = attempts.GetValueOrDefault(value);
            string version = peer?.Version ?? device?.Version ?? "";
            RemoteComputerState state = request?.Step switch
            {
                RemoteLinkStep.Allow => RemoteComputerState.Asking,
                RemoteLinkStep.Confirm => RemoteComputerState.Confirming,
                RemoteLinkStep.Allowed => RemoteComputerState.Allowed,
                _ => link is null && attempt is { Result: null } ? RemoteComputerState.Waiting
                    : peer is null ? RemoteComputerState.Offline
                    : link is not null ? RemoteComputerState.Online
                    : attempt?.Result switch
                    {
                        RemoteLinkResult.Denied => RemoteComputerState.Denied,
                        RemoteLinkResult.Unreachable => RemoteComputerState.Unreachable,
                        RemoteLinkResult.Unsupported => RemoteComputerState.Outdated,
                        _ => IsOutdated(version) ? RemoteComputerState.Outdated : RemoteComputerState.Online,
                    },
            };
            var computer = new RemoteComputer(
                key, ComputerName(device?.Name, request?.Name, link?.Name, peer?.Name),
                PlatformName(peer?.Platform ?? device?.Platform ?? request?.Platform ?? link?.Platform ?? ""),
                version, device?.LastSeenAt, link is not null, device is not null, state,
                request?.Code ?? (state == RemoteComputerState.Waiting ? attempt!.Code : null));
            computers.Add((computer, link is not null || state != RemoteComputerState.Offline,
                device?.CreatedAt ?? link?.ApprovedAt ?? DateTimeOffset.MaxValue));
        }

        return
        [
            .. computers.OrderByDescending(entry => entry.IsActive)
                .ThenBy(entry => entry.IsActive ? entry.Joined.UtcTicks : -(entry.Computer.LastConnectedAt?.UtcTicks ?? 0))
                .ThenBy(entry => entry.Computer.Key.Value, StringComparer.Ordinal)
                .Select(entry => entry.Computer),
        ];
    }

    public string GetName(RemotePublicKey key)
        => GetComputers().FirstOrDefault(computer => computer.Key.Equals(key))?.Name ?? SettingsStrings.OtherComputers_Unknown;

    // Reads the account's list again. A call while it is being read has it read once more, so the caller's news is in it.
    public Task RefreshAsync()
    {
        Task loading;
        lock (_gate)
        {
            if (_disposed || _account is null) return Task.CompletedTask;
            if (_isLoading)
            {
                _loadAgain = true;
                return _loading;
            }
            _isLoading = true;
            loading = _loading = Task.Run(LoadAsync);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return loading;
    }

    private async Task LoadAsync()
    {
        while (true)
        {
            string? account;
            int changes;
            lock (_gate)
            {
                account = _account;
                changes = _changes;
                _loadAgain = false;
            }
            IReadOnlyList<RemoteDeviceResponse>? devices = null;
            try
            {
                if (account is not null) devices = await _api.ListRemoteDevicesAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!_stop.IsCancellationRequested)
                    _logger.LogWarning(ex, "Could not load the computers of the account.");
            }
            bool done;
            lock (_gate)
            {
                // The list of an account that has signed out meanwhile is not this one's.
                if (changes != _changes) _loadAgain = true;
                else if (account == _account && account is not null)
                {
                    _loadFailed = devices is null;
                    _published = devices ?? _published;
                }
                done = !_loadAgain || _disposed;
                if (done) _isLoading = false;
            }
            Changed?.Invoke(this, EventArgs.Empty);
            if (done) return;
        }
    }

    // Asks the user of the other computer for the link. The answer shows in the state of the computer, and in a
    // notification when this user is to confirm the code and once the two are linked.
    public void Connect(RemoteComputer computer)
    {
        var attempt = new Attempt();
        lock (_gate)
        {
            if (_disposed || _attempts.TryGetValue(computer.Key, out Attempt? current) && current.Result is null) return;
            _attempts[computer.Key] = attempt;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        _ = Task.Run(() => ConnectAsync(computer, attempt));
    }

    private async Task ConnectAsync(RemoteComputer computer, Attempt attempt)
    {
        RemoteLinkResult? result = null;
        try
        {
            result = await _host.LinkAsync(computer.Key, computer.Name, computer.Platform,
                new RemoteComputerLinkParams(OwnName, RemoteControlService.Platform),
                code =>
                {
                    attempt.Code = code;
                    Changed?.Invoke(this, EventArgs.Empty);
                }, attempt.Cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (attempt.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ReportSaveFailure(ex); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not ask another computer for the link.");
            result = RemoteLinkResult.Unreachable;
        }

        // What became of the question is told while the computer is there.
        bool forget = result is null or RemoteLinkResult.Linked || _host.OnlinePeers.All(peer => peer.Key != computer.Key.Value);
        lock (_gate)
        {
            attempt.Result = result;
            if (forget && _attempts.TryGetValue(computer.Key, out Attempt? current) && current == attempt)
                _attempts.Remove(computer.Key);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        if (result == RemoteLinkResult.Linked)
        {
            _notifications.ShowSuccess(string.Format(SettingsStrings.OtherComputers_LinkedTitle, computer.Name),
                SettingsStrings.OtherComputers_LinkedMessage);
        }
    }

    // Takes the question back, or gives up when the code differs.
    public void Cancel(RemoteComputer computer) => Cancel(computer.Key);

    private void Cancel(RemotePublicKey computer)
    {
        Attempt? attempt;
        lock (_gate) _attempts.Remove(computer, out attempt);
        attempt?.Cancellation.Cancel();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // Allows what a computer asks for, or confirms the code of one that allowed it.
    public void Allow(RemoteComputer computer)
    {
        if (FindRequest(computer) is { } request) Allow(request);
    }

    public void Deny(RemoteComputer computer)
    {
        if (FindRequest(computer) is { } request) _host.DenyLink(request);
    }

    private RemoteLinkRequest? FindRequest(RemoteComputer computer)
        => _host.LinkRequests.FirstOrDefault(request => request.Key.Equals(computer.Key) && request.Code == computer.Code);

    private void Allow(RemoteLinkRequest request)
    {
        try { _host.AllowLink(request); }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex)) { ReportSaveFailure(ex); }
    }

    // Ends the link on both computers.
    public async Task UnlinkAsync(RemoteComputer computer)
    {
        try { await _host.UnlinkAsync(computer.Key).ConfigureAwait(false); }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex)) { ReportSaveFailure(ex); }
    }

    private void ReportSaveFailure(Exception exception)
    {
        _logger.LogWarning(exception, "Could not save the linked computers.");
        _notifications.ShowWarning(SettingsStrings.OtherComputers, SettingsStrings.RemoteControl_SaveFailed);
    }

    public Task<bool> RenameAsync(RemoteComputer computer, string name) => RenameAsync(computer.Key, name);

    public async Task<bool> RenameOwnAsync(string name)
        => _host.PublicKey is { } own && await RenameAsync(own, name).ConfigureAwait(false);

    private Task<bool> RenameAsync(RemotePublicKey key, string name)
        => ChangeListAsync(async cancellationToken =>
        {
            RemoteDeviceResponse renamed = await _api.RenameRemoteDeviceAsync(key.Fingerprint, name, cancellationToken).ConfigureAwait(false);
            return devices => [.. devices.Select(device => device.Key == renamed.Key ? renamed : device)];
        });

    // Takes a computer that is not used any more out of the account's list. It is back when it connects again.
    public Task<bool> RemoveFromListAsync(RemoteComputer computer)
        => ChangeListAsync(async cancellationToken =>
        {
            await _api.ForgetRemoteDeviceAsync(computer.Key.Fingerprint, cancellationToken).ConfigureAwait(false);
            return devices => [.. devices.Where(device => device.Key != computer.Key.Value)];
        });

    private async Task<bool> ChangeListAsync(
        Func<CancellationToken, Task<Func<IReadOnlyList<RemoteDeviceResponse>, IReadOnlyList<RemoteDeviceResponse>>>> change)
    {
        string? account;
        lock (_gate) account = _account;
        try
        {
            var apply = await change(_stop.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _changes++;
                if (account == _account && _published is not null) _published = apply(_published);
            }
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            if (!_stop.IsCancellationRequested) _logger.LogWarning(ex, "Could not change the computers of the account.");
            return false;
        }
    }

    private void OnChanged(object? sender, EventArgs e)
    {
        // A computer that comes back starts over.
        var online = _host.OnlinePeers.Select(peer => peer.Key).ToHashSet();
        lock (_gate)
        {
            foreach (RemotePublicKey gone in _attempts.Where(pair => pair.Value.Result is not null && !online.Contains(pair.Key.Value))
                         .Select(pair => pair.Key).ToArray())
                _attempts.Remove(gone);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // The list and the questions belong to the account.
    private void OnUserChanged(AuthenticatedUser? user)
    {
        Attempt[] attempts;
        lock (_gate)
        {
            if (_account == user?.Profile.Id) return;
            _account = user?.Profile.Id;
            _published = null;
            _loadFailed = false;
            _loadAgain = _isLoading;
            attempts = [.. _attempts.Values];
            _attempts.Clear();
        }
        foreach (Attempt attempt in attempts) attempt.Cancellation.Cancel();
        // The store takes on the new account next, and must not get a computer of the one before.
        foreach (RemoteLinkRequest request in _host.LinkRequests) _host.DenyLink(request);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // Shows a notification for each step of a link that is being made, for as long as it waits.
    private void OnLinkRequestsChanged(object? sender, EventArgs e)
    {
        var added = new List<(RemoteLinkRequest Request, CancellationToken Dismissed)>();
        CancellationTokenSource[] done;
        lock (_gate)
        {
            // Read in here, so that of two changes at once the later one is not undone by the earlier one.
            IReadOnlyList<RemoteLinkRequest> requests = _host.LinkRequests;
            RemoteLinkRequest[] gone = [.. _prompts.Keys.Except(requests)];
            done = [.. gone.Select(request => _prompts[request])];
            foreach (RemoteLinkRequest request in gone) _prompts.Remove(request);
            foreach (RemoteLinkRequest request in requests)
            {
                if (_disposed || _prompts.ContainsKey(request)) continue;
                var dismiss = new CancellationTokenSource();
                _prompts[request] = dismiss;
                added.Add((request, dismiss.Token));
            }
        }
        foreach (CancellationTokenSource dismiss in done)
        {
            dismiss.Cancel();
            dismiss.Dispose();
        }
        foreach (var (request, dismissed) in added) Prompt(request, dismissed);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // Stays until the user has answered here or in the Account settings, or the other computer is done.
    private void Prompt(RemoteLinkRequest request, CancellationToken dismissed)
    {
        string? published;
        lock (_gate) published = _published?.FirstOrDefault(device => device.Key == request.Key.Value)?.Name;
        // Stands in the title only: nobody but Beutl decides what the text with the code says.
        string name = ComputerName(published, request.Name);
        Notification notification = request.Step switch
        {
            RemoteLinkStep.Allow => new Notification(
                string.Format(SettingsStrings.OtherComputers_RequestTitle, name),
                string.Format(SettingsStrings.OtherComputers_RequestMessage, request.Code),
                NotificationType.Warning,
                Actions:
                [
                    new NotificationAction(SettingsStrings.RemoteControl_Allow, () => Allow(request)) { IsPrimary = true },
                    new NotificationAction(SettingsStrings.RemoteControl_Deny, () => _host.DenyLink(request)),
                ]),
            RemoteLinkStep.Confirm => new Notification(
                string.Format(SettingsStrings.OtherComputers_ConfirmTitle, name),
                $"{SettingsStrings.OtherComputers_ConfirmMessage}\n{request.Code}",
                NotificationType.Warning,
                Actions:
                [
                    new NotificationAction(SettingsStrings.OtherComputers_Connect, () => Allow(request)) { IsPrimary = true },
                    new NotificationAction(Strings.Cancel, () => Cancel(request.Key)),
                ]),
            _ => new Notification(
                string.Format(SettingsStrings.OtherComputers_AllowedTitle, name),
                $"{SettingsStrings.OtherComputers_AllowedMessage}\n{request.Code}",
                NotificationType.Success),
        };
        _notifications.Show(notification with { Expiration = Timeout.InfiniteTimeSpan, CancellationToken = dismissed });
    }

    private static string ComputerName(params ReadOnlySpan<string?> names)
    {
        foreach (string? name in names)
        {
            if (name is not null && RemoteLabel.Clean(name) is { Length: > 0 } label) return label;
        }
        return SettingsStrings.OtherComputers_Unknown;
    }

    internal static bool IsOutdated(string version)
        => NuGetVersion.TryParse(version, out NuGetVersion? parsed) && parsed >= s_firstRelease && parsed < s_firstVersion;

    // What people call the system that RemoteControlService.Platform names by its version.
    internal static string PlatformName(string platform)
    {
        const string windows = "Windows ";
        const string mac = "macOS ";
        if (platform.StartsWith(windows, StringComparison.Ordinal) && Version.TryParse(platform[windows.Length..], out Version? version))
            return version is { Major: 10, Build: >= 22000 } ? "Windows 11" : $"{windows}{version.Major}";
        if (platform.StartsWith(mac, StringComparison.Ordinal) && Version.TryParse(platform[mac.Length..], out version))
            return $"{mac}{version.Major}.{version.Minor}";
        return platform;
    }

    public void Dispose()
    {
        Attempt[] attempts;
        CancellationTokenSource[] prompts;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            attempts = [.. _attempts.Values];
            _attempts.Clear();
            prompts = [.. _prompts.Values];
            _prompts.Clear();
        }
        _userSubscription.Dispose();
        _host.LinkRequestsChanged -= OnLinkRequestsChanged;
        _host.PeersChanged -= OnChanged;
        _store.Changed -= OnChanged;
        _stop.Cancel();
        foreach (Attempt attempt in attempts) attempt.Cancellation.Cancel();
        foreach (CancellationTokenSource dismiss in prompts)
        {
            dismiss.Cancel();
            dismiss.Dispose();
        }
    }

    // One question to another computer. Result is null while it waits.
    private sealed class Attempt
    {
        public CancellationTokenSource Cancellation { get; } = new();

        public volatile string? Code;

        public RemoteLinkResult? Result { get; set; }
    }
}
