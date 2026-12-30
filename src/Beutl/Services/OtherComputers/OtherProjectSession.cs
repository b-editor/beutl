using System.Text.Json;
using Beutl.Logging;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.OtherComputers;

internal enum OtherProjectState
{
    Opening,
    Open,
    // The other computer is gone for a moment.
    Reconnecting,
    // It is gone for longer. The project opens again once it is back.
    Offline,
    // Its user has ended it there.
    Ended,
    // It cannot be opened, or not any more. OtherProjectSession.Failure says why.
    Failed,
}

// A project on another computer that is used from here. It stays loaded over there for as long as this lasts, and nothing of what that
// computer shows changes. Everything is raised on any thread.
internal sealed class OtherProjectSession : IAsyncDisposable
{
    private static readonly TimeSpan s_checkInterval = TimeSpan.FromSeconds(1);
    // A connection that is gone for a moment needs no word.
    private static readonly TimeSpan s_quiet = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan s_longestPause = TimeSpan.FromMinutes(1);
    private static readonly string[] s_capabilities =
    [
        RemoteProjectMethods.Capability, RemoteThreadMethods.Capability, RemoteThreadMethods.PagingCapability, RemoteThreadMethods.RewindCapability,
        RemoteThreadWriteMethods.Capability, RemoteThreadWriteMethods.SurfaceCapability, RemoteThreadWriteMethods.EditCapability,
        RemoteThreadWriteMethods.BackgroundCapability,
        RemoteTimelineMethods.Capability, RemotePlaybackMethods.Capability,
    ];

    private readonly ILogger _logger = Log.CreateLogger<OtherProjectSession>();
    private readonly RemoteDesktopHost _host;
    private readonly CancellationTokenSource _closing = new();
    private readonly object _gate = new();
    // Completes when something may have changed, and has made way for another one by then.
    private TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _running = Task.CompletedTask;
    // The connection on which the project is open, and the one to come.
    private RemoteComputerConnection? _connection;
    private TaskCompletionSource<RemoteComputerConnection> _opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private OtherProjectState _state;
    private Stay? _stay;

    // From one opening to its end. The next one can begin while the end of this one is still being cleared up.
    private sealed class Stay
    {
        // It has ended or failed.
        public volatile bool IsOver;
    }

    public OtherProjectSession(RemoteDesktopHost host, RemotePublicKey computer, string computerName, RemoteProject project)
    {
        _host = host;
        Computer = computer;
        ComputerName = computerName;
        Project = project;
    }

    public RemotePublicKey Computer { get; }

    public string ComputerName { get; }

    // As the other computer has told last.
    public RemoteProject Project { get; private set; }

    // What came of opening it. Null before that.
    public RemoteProjectOpened? Opened { get; private set; }

    // Of the scene that the project opens with.
    public RemoteTimelineOverview? Timeline { get; private set; }

    public OtherProjectState State { get { lock (_gate) return _state; } }

    public Exception? Failure { get; private set; }

    public event Action? StateChanged;

    public event Action? ProjectChanged;

    public event Action? TimelineChanged;

    // The project is open on a new connection. What was asked on the one before has failed, and what was told meanwhile has not arrived.
    public event Action? Reopened;

    // What the other computer tells by itself, in its order: the method and its parameters.
    public event Action<string, JsonElement?>? Told;

    // How long to wait after so many failures. A test sets another one.
    internal Func<int, TimeSpan> GetPause { get; set; } = static failures =>
    {
        TimeSpan pause = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(failures, 10)) / 2);
        return pause < s_longestPause ? pause : s_longestPause;
    };

    // Also after it has ended or failed.
    public void Open()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing.IsCancellationRequested, this);
            if (_stay is { IsOver: false }) return;

            Stay stay = _stay = new Stay();
            Task before = _running;
            Failure = null;
            if (_opening.Task.IsCompleted) _opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _running = Task.Run(() => RunAsync(stay, before));
        }
    }

    // Asks the other computer for something, once the project is open there.
    public async Task<TResult> RequestAsync<TParams, TResult>(string capability, string method, TParams parameters, CancellationToken cancellationToken)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
        RemoteComputerConnection connection = await WaitUntilOpenAsync(ending.Token).ConfigureAwait(false);
        return await connection.RequestAsync<TParams, TResult>(capability, method, parameters, ending.Token).ConfigureAwait(false);
    }

    // The same for what has no answer.
    public async Task TellAsync<TParams>(string capability, string method, TParams parameters, CancellationToken cancellationToken)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
        RemoteComputerConnection connection = await WaitUntilOpenAsync(ending.Token).ConfigureAwait(false);
        await connection.RequestAsync(capability, method, parameters, ending.Token).ConfigureAwait(false);
    }

    private void Wake() => Interlocked.Exchange(ref _change, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private Task<RemoteComputerConnection> WaitUntilOpenAsync(CancellationToken cancellationToken)
    {
        lock (_gate) return _connection is { } connection ? Task.FromResult(connection) : _opening.Task.WaitAsync(cancellationToken);
    }

    private async Task RunAsync(Stay stay, Task before)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        CancellationToken closing = _closing.Token;
        EventHandler onPeersChanged = (_, _) => Wake();
        _host.PeersChanged += onPeersChanged;
        try
        {
            for (int failures = 0; !stay.IsOver;)
            {
                Show(stay, IsOnline ? OtherProjectState.Opening : OtherProjectState.Offline);
                while (true)
                {
                    Task change = Volatile.Read(ref _change).Task;
                    if (IsOnline) break;

                    await change.WaitAsync(closing).ConfigureAwait(false);
                }

                Show(stay, OtherProjectState.Opening);
                try
                {
                    await using RemoteComputerConnection connection = await _host.ConnectAsync(
                        Computer, s_capabilities, (_, method, parameters) => Hear(stay, method, parameters), closing).ConfigureAwait(false);
                    await UseAsync(stay, connection, () => failures = 0, closing).ConfigureAwait(false);
                }
                catch (RemoteComputerException ex) when (ex.Error == RemoteComputerError.Offline)
                {
                    _logger.LogInformation(ex, "Another computer with a project that is used here is away.");
                }
                finally
                {
                    Close();
                }

                if (stay.IsOver) return;

                Show(stay, OtherProjectState.Offline);
                await Task.Delay(GetPause(++failures), closing).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is RemoteComputerException or RemoteRpcException or ObjectDisposedException)
        {
            _logger.LogWarning(ex, "A project on another computer cannot be used.");
            Failure = ex;
            Show(stay, OtherProjectState.Failed);
            stay.IsOver = true;
        }
        finally
        {
            _host.PeersChanged -= onPeersChanged;
            lock (_gate)
            {
                // Whoever waits for the next one goes on to wait.
                if (_stay == stay) _opening.TrySetCanceled();
            }
        }
    }

    private bool IsOnline => _host.OnlinePeers.Any(peer => peer.Key == Computer.Value);

    // For as long as the other computer is there.
    private async Task UseAsync(Stay stay, RemoteComputerConnection connection, Action onOpened, CancellationToken closing)
    {
        bool isRenewed = true;
        EventHandler onRenewed = (_, _) =>
        {
            Volatile.Write(ref isRenewed, true);
            Wake();
        };
        EventHandler onLost = (_, _) => Wake();
        connection.Renewed += onRenewed;
        connection.Lost += onLost;
        try
        {
            long connected = Stopwatch.GetTimestamp();
            while (true)
            {
                Task change = Volatile.Read(ref _change).Task;
                if (connection.LostReason is not null || stay.IsOver) break;

                if (Interlocked.Exchange(ref isRenewed, false))
                {
                    await OpenAsync(connection, closing).ConfigureAwait(false);
                    onOpened();
                }

                if (connection.Session.IsConnected)
                {
                    connected = Stopwatch.GetTimestamp();
                    if (!Volatile.Read(ref isRenewed)) Show(stay, OtherProjectState.Open);
                }
                else if (Stopwatch.GetElapsedTime(connected) > s_quiet)
                {
                    Show(stay, OtherProjectState.Reconnecting);
                }

                await Task.WhenAny(change, Task.Delay(s_checkInterval, closing)).ConfigureAwait(false);
                closing.ThrowIfCancellationRequested();
            }

            if (!stay.IsOver && connection.LostReason is { } reason and not RemoteComputerError.Offline) throw new RemoteComputerException(reason);
        }
        finally
        {
            connection.Renewed -= onRenewed;
            connection.Lost -= onLost;
        }
    }

    private async Task OpenAsync(RemoteComputerConnection connection, CancellationToken closing)
    {
        Close();
        // The last one that came to be. Without it, a turn would not have the ID that it gets here.
        if (!connection.Session.Supports(RemoteThreadWriteMethods.EditCapability)) throw new RemoteComputerException(RemoteComputerError.Unsupported);

        RemoteProjectOpened opened = await connection.RequestAsync<RemoteProjectOpenParams, RemoteProjectOpened>(
            RemoteProjectMethods.Capability, RemoteProjectMethods.Open, new RemoteProjectOpenParams(Project.Id), closing).ConfigureAwait(false);
        // It tells of changes from then on.
        await connection.RequestAsync<object?, RemoteProjectList>(RemoteProjectMethods.Capability, RemoteProjectMethods.List, null, closing).ConfigureAwait(false);
        RemoteTimelineOverview timeline = await connection.RequestAsync<RemoteTimelineParams, RemoteTimelineOverview>(
            RemoteTimelineMethods.Capability, RemoteTimelineMethods.Subscribe, new RemoteTimelineParams(opened.Project.Id, opened.PreviewScene), closing)
            .ConfigureAwait(false);
        lock (_gate)
        {
            Opened = opened;
            Project = opened.Project;
            Timeline = timeline;
            _connection = connection;
            _opening.TrySetResult(connection);
        }

        ProjectChanged?.Invoke();
        TimelineChanged?.Invoke();
        Reopened?.Invoke();
    }

    // Whoever asks for something waits until it is open again.
    private void Close()
    {
        lock (_gate)
        {
            if (_connection is null) return;

            _connection = null;
            _opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void Hear(Stay stay, string method, JsonElement? parameters)
    {
        switch (method)
        {
            case RemoteProjectMethods.Changed:
                if (RemoteJson.FromElement<RemoteProjectsChanged>(parameters)?.Changed.FirstOrDefault(project => project?.Id == Project.Id) is not { } changed) return;

                Project = changed;
                ProjectChanged?.Invoke();
                break;
            case RemoteTimelineMethods.Changed:
                if (RemoteJson.FromElement<RemoteTimelineOverview>(parameters) is not { } timeline || timeline.ProjectId != Project.Id) return;

                Timeline = timeline;
                TimelineChanged?.Invoke();
                break;
            case RemoteProjectMethods.Ended:
                if (RemoteJson.FromElement<RemoteProjectEnded>(parameters)?.Id != Project.Id) return;

                Show(stay, OtherProjectState.Ended);
                stay.IsOver = true;
                Wake();
                break;
            default:
                Told?.Invoke(method, parameters);
                break;
        }
    }

    private void Show(Stay stay, OtherProjectState state)
    {
        lock (_gate)
        {
            // Nothing comes after the end but another opening.
            if (_state == state || stay.IsOver || _stay != stay) return;

            _state = state;
        }

        StateChanged?.Invoke();
    }

    // The other computer lets go of the project. Its agents go on.
    public async ValueTask DisposeAsync()
    {
        Task running;
        RemoteComputerConnection? connection;
        lock (_gate)
        {
            if (_closing.IsCancellationRequested) return;

            running = _running;
            connection = _connection;
        }

        try
        {
            // The end of the session would tell it as well, but only after the time that it may take to come back.
            if (connection?.Session.IsConnected == true)
            {
                await connection.RequestAsync(RemoteProjectMethods.Capability, RemoteProjectMethods.Close, new RemoteProjectCloseParams(Project.Id), _closing.Token)
                    .WaitAsync(s_quiet).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is RemoteComputerException or RemoteRpcException or TimeoutException or OperationCanceledException)
        {
            _logger.LogInformation(ex, "Another computer was not told that a project is not used here any more.");
        }

        await _closing.CancelAsync().ConfigureAwait(false);
        await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
