using System.Text.Json;
using Avalonia.Threading;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Models;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services.OtherComputers;

// Plays the scene of a project on another computer here. The playhead is kept over there, apart from the one of its user, as for a phone. On
// the UI thread.
internal sealed class OtherProjectPlayer : IAsyncDisposable
{
    private static readonly TimeSpan s_frameInterval = TimeSpan.FromSeconds(1.0 / 30);

    private readonly ILogger _logger = Log.CreateLogger<OtherProjectPlayer>();
    private readonly CancellationTokenSource _closing = new();
    private readonly OtherProjectSession _session;
    private readonly DispatcherTimer _timer;
    private readonly IDisposable _streamChanged;
    // What the user does goes over one after the other.
    private Task _requests = Task.CompletedTask;
    private int _requested;
    // The last of them, if it is one that nobody has sent yet.
    private Target? _target;
    // The other computer tells of a change before it answers what was asked, so that this is never older than an answer.
    private volatile Heard? _heard;
    // The playhead that goes on by itself: where it was, and when.
    private (MediaTime Position, long At)? _playing;
    // What the pictures show only a little later.
    private Heard? _next;
    private bool _waitsForStream;

    // Owns the stream. The project may be open already.
    public OtherProjectPlayer(OtherProjectSession session, OtherProjectStream stream)
    {
        _session = session;
        Stream = stream;
        _timer = new DispatcherTimer(s_frameInterval, DispatcherPriority.Render, (_, _) => MovePlayhead()) { IsEnabled = false };
        _session.Reopened += OnReopened;
        _session.Told += OnTold;
        _streamChanged = stream.State.Subscribe(OnStreamChanged);
        if (_session.State == OtherProjectState.Open) OnReopened();
    }

    // The playback as the other computer told it, and when that came.
    private sealed record Heard(RemotePlaybackState State, long At);

    private sealed class Target
    {
        public required MediaTime Position { get; set; }
    }

    public OtherProjectStream Stream { get; }

    // Of the picture that shows.
    public ReactivePropertySlim<MediaTime> Position { get; } = new();

    public ReactivePropertySlim<bool> IsPlaying { get; } = new();

    // Goes on from the start when the end is reached.
    public ReactivePropertySlim<bool> IsLoopEnabled { get; } = new();

    public ReactivePropertySlim<RenderScale> Resolution { get; } = new(RenderScale.Full);

    // Of the scene.
    public ReactivePropertySlim<MediaTime> Duration { get; } = new();

    public ReactivePropertySlim<Rational> FrameRate { get; } = new(IFrameRateSource.DefaultFrameRate);

    public MediaTime LastFrame
    {
        get
        {
            long frames = Duration.Value.ToFrame(FrameRate.Value, MidpointRounding.ToPositiveInfinity);
            return MediaTime.FromFrames(Math.Max(0, frames - 1), FrameRate.Value);
        }
    }

    private string ProjectId => _session.Project.Id;

    private void Post(Action action)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing.IsCancellationRequested) action();
        });
    }

    // ---- what the user does

    public Task PlayPauseAsync() => IsPlaying.Value ? PauseAsync() : PlayAsync();

    // Once there is a stream, as nobody would see the beginning before that.
    public Task PlayAsync()
    {
        if (IsPlaying.Value) return Task.CompletedTask;

        // It is also what the user does to try again.
        if (Stream.State.Value is not (OtherProjectStreamState.Connecting or OtherProjectStreamState.Connected)) Stream.Connect();
        switch (Stream.State.Value)
        {
            case OtherProjectStreamState.Connecting:
                IsPlaying.Value = _waitsForStream = true;
                return Task.CompletedTask;
            case OtherProjectStreamState.Connected:
                IsPlaying.Value = true;
                return AskToPlayAsync();
            default:
                return Task.CompletedTask;
        }
    }

    private Task AskToPlayAsync() => RequestAsync(token => AskAsync(RemotePlaybackMethods.Play, new RemotePlaybackParams(ProjectId), token));

    // On the picture that the user sees. The other computer is a little further by now.
    public Task PauseAsync()
    {
        if (!IsPlaying.Value) return Task.CompletedTask;

        if (_waitsForStream)
        {
            Stay();
            return Task.CompletedTask;
        }

        MediaTime position = Position.Value;
        Stream.IsHeld = true;
        Stay();
        return RequestAsync(async token =>
        {
            try
            {
                await AskAsync(RemotePlaybackMethods.Pause, new RemotePlaybackParams(ProjectId), token);
                return await AskAsync(RemotePlaybackMethods.Seek, new RemotePlaybackSeekParams(ProjectId, position.ToSeconds()), token);
            }
            finally
            {
                Stream.IsHeld = false;
            }
        });
    }

    // While one waits to be sent, only the last of the others follows it, as when the playhead is dragged.
    public Task SeekAsync(MediaTime position)
    {
        MediaTime last = LastFrame;
        position = position < MediaTime.Zero ? MediaTime.Zero : position > last ? last : position;
        Position.Value = position;
        // It goes on from there once the other computer does.
        (_playing, _next) = (null, null);
        if (_target is { } waiting)
        {
            waiting.Position = position;
            return _requests;
        }

        var target = new Target { Position = position };
        return RequestAsync(async token =>
        {
            if (_target == target) _target = null;
            Heard heard = await AskAsync(RemotePlaybackMethods.Seek, new RemotePlaybackSeekParams(ProjectId, target.Position.ToSeconds()), token);
            if (heard.State.IsPlaying) Stream.Skip();
            return heard;
        }, target);
    }

    public Task StepAsync(int frames)
    {
        if (IsPlaying.Value) _ = PauseAsync();
        return SeekAsync((Position.Value + MediaTime.FromFrames(frames, FrameRate.Value)).RoundToFrame(FrameRate.Value, MidpointRounding.AwayFromZero));
    }

    public Task SetResolutionAsync(RenderScale resolution)
    {
        if (Resolution.Value == resolution) return Task.CompletedTask;

        Resolution.Value = resolution;
        return RequestAsync(token => AskAsync(RemotePlaybackMethods.SetResolution, new RemotePlaybackResolutionParams(ProjectId, ToRemote(resolution)), token));
    }

    private static RemotePlaybackResolution ToRemote(RenderScale resolution) => resolution switch
    {
        RenderScale.Half => RemotePlaybackResolution.Half,
        RenderScale.Quarter => RemotePlaybackResolution.Quarter,
        _ => RemotePlaybackResolution.Full,
    };

    // ask gives what was told last. It counts only when the user has done nothing else since.
    private Task RequestAsync(Func<CancellationToken, Task<Heard>> ask, Target? target = null)
    {
        _requested++;
        _target = target;
        return _requests = RunAsync(_requests);

        async Task RunAsync(Task before)
        {
            await before;
            Heard? heard = null;
            try
            {
                heard = await ask(_closing.Token);
            }
            catch (Exception ex) when (ex is RemoteComputerException or RemoteRpcException or OperationCanceledException or ObjectDisposedException)
            {
                // The other computer is away, which shows otherwise, or has closed the project.
                _logger.LogInformation(ex, "The playback of a project on another computer was not changed.");
            }

            if (--_requested > 0 || _closing.IsCancellationRequested) return;

            if (heard is null) Stay();
            else Take(heard);
        }
    }

    private async Task<Heard> AskAsync<TParams>(string method, TParams parameters, CancellationToken cancellationToken)
    {
        _heard = null;
        RemotePlaybackState state = await _session.RequestAsync<TParams, RemotePlaybackState>(RemotePlaybackMethods.Capability, method, parameters, cancellationToken);
        return _heard ?? new Heard(state, Stopwatch.GetTimestamp());
    }

    // ---- what happens over there

    // The other computer has forgotten the playback of the last connection.
    private void OnReopened() => Post(() =>
    {
        Stay();
        Stream.Forget();
        MediaTime position = Position.Value;
        _ = RequestAsync(async token =>
        {
            Heard heard = await AskAsync(RemotePlaybackMethods.State, new RemotePlaybackParams(ProjectId, _session.Opened?.PreviewScene), token);
            if (position > MediaTime.Zero) heard = await AskAsync(RemotePlaybackMethods.Seek, new RemotePlaybackSeekParams(ProjectId, position.ToSeconds()), token);
            if (Resolution.Value != RenderScale.Full)
                heard = await AskAsync(RemotePlaybackMethods.SetResolution, new RemotePlaybackResolutionParams(ProjectId, ToRemote(Resolution.Value)), token);
            Stream.Connect();
            return heard;
        });
    });

    private void OnStreamChanged(OtherProjectStreamState state)
    {
        if (state == OtherProjectStreamState.Connected && _waitsForStream)
        {
            _waitsForStream = false;
            _ = AskToPlayAsync();
        }
        else if (state is not (OtherProjectStreamState.None or OtherProjectStreamState.Connecting or OtherProjectStreamState.Connected))
        {
            // Nobody sees or hears it.
            _ = PauseAsync();
        }
    }

    // The scene has another length or size now, or its end was reached, or it is what was asked for.
    private void OnTold(string method, JsonElement? parameters)
    {
        if (method != RemotePlaybackMethods.Changed || RemoteJson.FromElement<RemotePlaybackState>(parameters) is not { } state || state.ProjectId != ProjectId) return;

        var heard = new Heard(state, Stopwatch.GetTimestamp());
        _heard = heard;
        Post(() =>
        {
            // Otherwise whoever has asked takes it.
            if (_requested == 0) Take(heard);
        });
    }

    private void Take(Heard heard)
    {
        RemotePlaybackState state = heard.State;
        Duration.Value = MediaTime.FromSeconds(state.Duration);
        if (Rational.TryParse(state.FrameRate, CultureInfo.InvariantCulture, out Rational rate) && rate > Rational.Zero) FrameRate.Value = rate;
        if (_playing is null)
        {
            Apply(heard);
            return;
        }

        MediaTime last = LastFrame;
        bool isAtEnd = MediaTime.FromSeconds(state.Position) + MediaTime.FromFrames(1, FrameRate.Value) >= last;
        // The playhead stays at the end until the other one has begun again.
        if (!state.IsPlaying && IsLoopEnabled.Value && isAtEnd && last > MediaTime.Zero) _ = AskToPlayAsync();
        else _next = heard;
    }

    private void Apply(Heard heard)
    {
        if (!heard.State.IsPlaying)
        {
            // Nobody has asked it to play yet when there is no stream.
            if (!_waitsForStream) Stay();
            Position.Value = MediaTime.FromSeconds(heard.State.Position);
            return;
        }

        _playing = (MediaTime.FromSeconds(heard.State.Position), heard.At);
        IsPlaying.Value = Stream.IsPlaying = true;
        _timer.Start();
    }

    // The playhead does not go on by itself.
    private void Stay()
    {
        (_playing, _next, _waitsForStream) = (null, null, false);
        _timer.Stop();
        IsPlaying.Value = Stream.IsPlaying = false;
    }

    // With the picture that shows, which is as much later than the one over there as the stream takes.
    private void MovePlayhead()
    {
        if (_next is { } next && Stopwatch.GetElapsedTime(next.At) >= Stream.Delay)
        {
            _next = null;
            Apply(next);
        }

        if (_playing is not { } playing) return;

        TimeSpan played = Stopwatch.GetElapsedTime(playing.At) - Stream.Delay;
        MediaTime position = played > TimeSpan.Zero ? playing.Position + MediaTime.FromTimeSpan(played) : playing.Position, last = LastFrame;
        position = position.RoundToFrame(FrameRate.Value, MidpointRounding.AwayFromZero);
        Position.Value = position > last ? last : position;
    }

    // Before the session, which ends the playback over there.
    public async ValueTask DisposeAsync()
    {
        if (_closing.IsCancellationRequested) return;

        await _closing.CancelAsync();
        _session.Reopened -= OnReopened;
        _session.Told -= OnTold;
        _streamChanged.Dispose();
        _timer.Stop();
        await Stream.DisposeAsync();
        await _requests;
    }
}
