using System.Text.Json;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.FFmpegIpc;
using Beutl.Logging;
using Beutl.Media;
using Beutl.PreviewStreaming;
using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services.OtherComputers;

internal enum OtherProjectStreamState
{
    // Nobody has asked for it yet.
    None,
    // Until the first picture is there, which the other computer may take some seconds to make.
    Connecting,
    Connected,
    // It does not get through. The user can try again.
    Failed,
    // This computer has no FFmpeg, which decodes it.
    NeedsFFmpeg,
    // The other computer cannot make it, and without FFmpeg it would not either.
    FailedThere,
    NeedsFFmpegThere,
}

// The pictures and the sound of a project on another computer, from the playback over there. The other computer tells what the two need to find
// each other, first directly, and then over a relay. On the UI thread, but for PictureShown.
internal sealed class OtherProjectStream : IAsyncDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<OtherProjectStream>();
    private readonly CancellationTokenSource _closing = new();
    private readonly OtherProjectSession _session;
    private readonly Func<CancellationToken, Task<PreviewIceServer[]>>? _getRelayServers;
    private volatile Attempt? _attempt;
    private Task _leaving = Task.CompletedTask;
    private Task _offering = Task.CompletedTask;
    private bool _isPlaying;

    // getRelayServers gives the servers for two computers that do not reach each other.
    public OtherProjectStream(OtherProjectSession session, Func<CancellationToken, Task<PreviewIceServer[]>>? getRelayServers = null)
    {
        _session = session;
        _getRelayServers = getRelayServers;
        _session.Told += OnTold;
    }

    // One connection.
    private sealed class Attempt(bool isRelayed)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");

        public bool IsRelayed => isRelayed;

        public CancellationTokenSource Over { get; } = new();

        public PreviewViewer? Viewer { get; set; }

        // Since when the two are connected.
        public long? Connected { get; set; }

        public bool HasPicture { get; set; }

        // Null once the other end has what the candidates belong to.
        public List<(string Candidate, string Mid)>? Found { get; set; } = [];

        public List<(string Candidate, string Mid)>? FoundThere { get; set; } = [];
    }

    public ReactivePropertySlim<OtherProjectStreamState> State { get; } = new();

    // The scene as it is at the playhead, on any thread. Whoever takes it owns it.
    public event Action<Bitmap>? PictureShown;

    // For tests.
    internal IReadOnlyList<PreviewIceServer> DirectServers { get; init; } = PreviewIceServer.Direct;

    internal Func<bool, IPreviewDecoder>? CreateDecoder { get; init; }

    internal Func<PreviewSoundDevice>? OpenSound { get; init; }

    // How much later than it comes something shows.
    internal TimeSpan Delay { get; init; } = StreamClock.UsualDelay;

    // How long the two may take to find each other: directly, and over a relay.
    internal (TimeSpan Direct, TimeSpan Relayed) Patience { get; set; } = (TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15));

    // A connection that has lasted for so long is good enough to be made again.
    internal TimeSpan Steady { get; init; } = TimeSpan.FromSeconds(10);

    // Whether the playback goes on over there, so that each picture has a time of its own.
    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            _isPlaying = value;
            if (_attempt?.Viewer is { } viewer) viewer.IsPlaying = value;
        }
    }

    // Nothing new shows until this is over.
    public bool IsHeld
    {
        set
        {
            if (_attempt?.Viewer is { } viewer) viewer.IsHeld = value;
        }
    }

    // What has come up to now is neither shown nor heard any more.
    public void Skip() => _attempt?.Viewer?.Skip();

    // Also again, after it has failed.
    public void Connect() => Connect(isRelayed: false);

    private void Connect(bool isRelayed)
    {
        Leave();
        if (_closing.IsCancellationRequested || _session.Opened is null) return;

        State.Value = OtherProjectStreamState.Connecting;
        var attempt = new Attempt(isRelayed);
        _attempt = attempt;
        _ = ConnectAsync(attempt);
    }

    // The other computer has forgotten the connection. When this one notices only later that it is lost, it makes no other one for it.
    public void Forget()
    {
        Leave();
        State.Value = OtherProjectStreamState.None;
    }

    private void Leave()
    {
        if (_attempt is not { } attempt) return;

        _attempt = null;
        attempt.Over.Cancel();
        if (attempt.Viewer is { } viewer) _leaving = Task.WhenAll(_leaving, viewer.DisposeAsync().AsTask());
    }

    private async Task ConnectAsync(Attempt attempt)
    {
        CancellationToken over = attempt.Over.Token;
        try
        {
            IReadOnlyList<PreviewIceServer> servers = DirectServers;
            if (attempt.IsRelayed)
            {
                servers = await _getRelayServers!(over);
                if (!servers.Any(server => server.Urls.Any(url => url.StartsWith("turn", StringComparison.Ordinal))))
                {
                    Fail(attempt);
                    return;
                }
            }

            if (_attempt != attempt) return;

            attempt.Viewer = new PreviewViewer(
                servers, attempt.IsRelayed, (kind, value, mid) => Post(attempt, () => _ = TellAsync(attempt, servers, kind, value, mid)),
                picture => Show(attempt, picture), error => Post(attempt, () => Fail(attempt, error)), OpenSound, CreateDecoder, Delay)
            {
                IsPlaying = IsPlaying,
            };
            await Task.Delay(attempt.IsRelayed ? Patience.Relayed : Patience.Direct, over);
            if (attempt.Connected is null) Fail(attempt);
        }
        catch (OperationCanceledException) when (over.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Fail(attempt, ex);
        }
    }

    private void Post(Attempt attempt, Action action)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_attempt == attempt) action();
        });
    }

    private void Show(Attempt attempt, Bitmap picture)
    {
        if (_attempt == attempt && PictureShown is { } shown) shown(picture);
        else picture.Dispose();
        if (attempt.HasPicture) return;

        attempt.HasPicture = true;
        Post(attempt, () => State.Value = OtherProjectStreamState.Connected);
    }

    // Hands over what this end has found.
    private async Task TellAsync(Attempt attempt, IReadOnlyList<PreviewIceServer> servers, PreviewTransportEventKind kind, string value, string mid)
    {
        try
        {
            switch (kind)
            {
                case PreviewTransportEventKind.Answer:
                    await (_offering = OfferAsync(_offering));
                    List<(string Candidate, string Mid)> found = attempt.Found ?? [];
                    attempt.Found = null;
                    foreach ((string candidate, string at) in found) await TellCandidateAsync(candidate, at);
                    break;
                case PreviewTransportEventKind.Candidate when attempt.Found is { } early:
                    early.Add((value, mid));
                    break;
                case PreviewTransportEventKind.Candidate:
                    await TellCandidateAsync(value, mid);
                    break;
                case PreviewTransportEventKind.State when value == "connected":
                    attempt.Connected = Stopwatch.GetTimestamp();
                    break;
                case PreviewTransportEventKind.State when value == "failed":
                    Fail(attempt);
                    break;
            }
        }
        catch (OperationCanceledException) when (attempt.Over.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is RemoteComputerException or RemoteRpcException or OperationCanceledException or ObjectDisposedException)
        {
            Fail(attempt, ex);
        }

        // The other computer keeps the connection that it was asked for last. An attempt that is over can still be about to ask, and has to do so first.
        async Task OfferAsync(Task before)
        {
            await before.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            await AskAsync(RemotePlaybackMethods.Offer, new RemotePreviewOfferParams(
                _session.Project.Id, attempt.Id, value,
                [.. servers.Select(server => new RemoteIceServer(server.Urls, server.Username, server.Credential))], attempt.IsRelayed), attempt.Over.Token);
        }

        Task TellCandidateAsync(string candidate, string at)
            => AskAsync(RemotePlaybackMethods.Candidate, new RemotePreviewCandidateParams(_session.Project.Id, attempt.Id, candidate, at), attempt.Over.Token);
    }

    private Task AskAsync<TParams>(string method, TParams parameters, CancellationToken cancellationToken)
        => _session.TellAsync(RemotePlaybackMethods.Capability, method, parameters, cancellationToken);

    private void OnTold(string method, JsonElement? parameters)
    {
        if (method != RemotePlaybackMethods.Signal || RemoteJson.FromElement<RemotePreviewSignal>(parameters) is not { } signal
            || signal.ProjectId != _session.Project.Id) return;

        Dispatcher.UIThread.Post(() =>
        {
            // One without an ID is about the whole stream.
            if (_attempt is { Viewer: { } viewer } attempt && signal.ConnectionId is var id && (id is null || id == attempt.Id)) OnSignal(attempt, viewer, signal);
        });
    }

    private void OnSignal(Attempt attempt, PreviewViewer viewer, RemotePreviewSignal signal)
    {
        switch (signal.Type)
        {
            case RemotePreviewSignalType.Answer when signal.Sdp is { } sdp && attempt.FoundThere is { } waiting:
                attempt.FoundThere = null;
                if (!viewer.Answer(sdp))
                {
                    Fail(attempt);
                    return;
                }

                foreach ((string candidate, string mid) in waiting) viewer.AddCandidate(candidate, mid);
                break;
            case RemotePreviewSignalType.Candidate when signal.Candidate is { Length: > 0 } candidate:
                if (attempt.FoundThere is { } early) early.Add((candidate, signal.SdpMid ?? "0"));
                else viewer.AddCandidate(candidate, signal.SdpMid ?? "0");
                break;
            case RemotePreviewSignalType.State when signal.State == "failed":
                Fail(attempt);
                break;
            case RemotePreviewSignalType.Error:
                _logger.LogWarning("Another computer makes no preview stream: {Reason}", signal.Message);
                GiveUp(signal.Component == ComputerExportServices.FFmpegId ? OtherProjectStreamState.NeedsFFmpegThere : OtherProjectStreamState.FailedThere);
                break;
        }
    }

    // The two do not reach each other, or not any more.
    private void Fail(Attempt attempt)
    {
        if (_attempt != attempt) return;

        if (attempt.Connected is { } connected && Stopwatch.GetElapsedTime(connected) >= Steady) Connect(attempt.IsRelayed);
        else if (!attempt.IsRelayed && _getRelayServers is not null) Connect(isRelayed: true);
        else GiveUp(OtherProjectStreamState.Failed);
    }

    // Another connection would not help.
    private void Fail(Attempt attempt, Exception error)
    {
        if (_attempt != attempt) return;

        _logger.LogWarning(error, "The preview of a project on another computer has failed.");
        GiveUp(error is FFmpegLibrariesNotFoundException ? OtherProjectStreamState.NeedsFFmpeg : OtherProjectStreamState.Failed);
    }

    private void GiveUp(OtherProjectStreamState state)
    {
        Leave();
        State.Value = state;
        // Otherwise the other computer goes on making it. One that is away forgets it by itself.
        if (_session.State == OtherProjectState.Open) _ = EndAsync();
    }

    private async Task EndAsync()
    {
        try
        {
            await AskAsync(RemotePlaybackMethods.Close, new RemotePlaybackParams(_session.Project.Id), _closing.Token);
        }
        catch (Exception ex) when (ex is RemoteComputerException or RemoteRpcException or OperationCanceledException or ObjectDisposedException)
        {
            _logger.LogInformation(ex, "Another computer was not told that nobody sees a preview any more.");
        }
    }

    // Before the session, which ends the playback over there.
    public async ValueTask DisposeAsync()
    {
        if (_closing.IsCancellationRequested) return;

        await _closing.CancelAsync();
        _session.Told -= OnTold;
        Leave();
        await _leaving;
    }
}
