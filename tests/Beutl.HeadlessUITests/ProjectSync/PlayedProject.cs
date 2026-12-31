using System.Collections.Concurrent;
using Beutl.Media;
using Beutl.PreviewStreaming;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.OtherComputers;

namespace Beutl.HeadlessUITests.ProjectSync;

// The playback of a project on another computer, as that one keeps it for this one, and its end of the stream, which connects for real. The test
// moves the playhead and makes the pictures.
internal sealed class PlayedProject
{
    private const string Viewer = "computer";
    private readonly object _gate = new();
    private RemoteMethods _methods = null!;
    private Func<string> _getProject = null!;
    private PreviewTransport? _transport;
    private uint _time;
    private byte _last = 1;

    // What it was asked to do, with its number.
    public ConcurrentQueue<string> Asked { get; } = new();

    public bool IsPlaying { get; private set; }

    // In seconds, as all of it.
    public double Position { get; private set; }

    public double Duration { get; private set; } = 1;

    public RemotePlaybackResolution Resolution { get; private set; }

    // It answers an offer only then.
    public Task Ready { get; set; } = Task.CompletedTask;

    // It tells how its playback is only then.
    public Task StateReady { get; set; } = Task.CompletedTask;

    // The two do not reach each other, which it tells at once.
    public bool IsOutOfReach { get; set; }

    // It has no picture when the two are connected.
    public bool IsSlow { get; set; }

    public bool IsConnected { get; private set; }

    // What the picture of a number looks like to whoever receives it.
    public Func<byte, Bitmap> Draw { get; set; } = static number => new Bitmap(number, 1);

    // Nothing is decoded before that, and nothing at all when it fails.
    public Task DecoderReady { get; set; } = Task.CompletedTask;

    // The end of the computer that uses the project, which has neither a decoder nor a sound device.
    public OtherProjectStream CreateStream(OtherProjectSession session) => new(session)
    {
        DirectServers = [],
        CreateDecoder = _ => new Decoder(this),
        OpenSound = static () => throw new InvalidOperationException("There is no sound device."),
        Delay = TimeSpan.FromMilliseconds(20),
        Patience = (TestLimits.Hang, TestLimits.Hang),
    };

    private sealed class Decoder(PlayedProject project) : IPreviewDecoder
    {
        public Task PrepareAsync(CancellationToken cancellationToken) => project.DecoderReady.WaitAsync(cancellationToken);

        public Task<Bitmap?> DecodePictureAsync(byte[] packet, CancellationToken cancellationToken) => Task.FromResult<Bitmap?>(project.Draw(packet[1]));

        public Task<float[]> DecodeSoundAsync(byte[] packet, CancellationToken cancellationToken) => Task.FromResult<float[]>([]);

        public void Dispose()
        {
        }
    }

    private RemotePlaybackState State => new(_getProject(), "Main.scene", IsPlaying, Position, Duration, "30", Resolution, [], RemotePreviewQuality.Full, true);

    // Also when the computer is started again, which has forgotten everything then.
    public void Register(RemoteMethods methods, Func<string> getProject)
    {
        _ = StopAsync();
        (_methods, _getProject) = (methods, getProject);
        (IsPlaying, Position, Resolution) = (false, 0, RemotePlaybackResolution.Full);
        const string capability = RemotePlaybackMethods.Capability;
        methods.Add<RemotePlaybackParams, RemotePlaybackState>(capability, RemotePlaybackMethods.State, async (_, _, token) =>
        {
            Asked.Enqueue("state");
            await StateReady.WaitAsync(token);
            lock (_gate) return State;
        });
        methods.Add<RemotePlaybackParams, RemotePlaybackState>(capability, RemotePlaybackMethods.Play, (_, _, _) => ChangeAsync("play", () =>
        {
            IsPlaying = true;
            if (Position >= Duration - 1 / 30.0) Position = 0;
        }));
        methods.Add<RemotePlaybackParams, RemotePlaybackState>(capability, RemotePlaybackMethods.Pause, (_, _, _) => ChangeAsync("pause", () => IsPlaying = false));
        methods.Add<RemotePlaybackSeekParams, RemotePlaybackState>(
            capability, RemotePlaybackMethods.Seek, (_, parameters, _) => ChangeAsync($"seek {parameters.Time:0.###}", () => Position = parameters.Time));
        methods.Add<RemotePlaybackResolutionParams, RemotePlaybackState>(
            capability, RemotePlaybackMethods.SetResolution, (_, parameters, _) => ChangeAsync($"{parameters.Resolution}", () => Resolution = parameters.Resolution));
        methods.Add<RemotePreviewOfferParams, object?>(capability, RemotePlaybackMethods.Offer, async (_, parameters, token) =>
        {
            Asked.Enqueue(parameters.RelayOnly ? "relayed" : "offer");
            await Ready.WaitAsync(token);
            if (IsOutOfReach)
            {
                Tell(new RemotePreviewSignal(_getProject(), RemotePreviewSignalType.State, parameters.ConnectionId, State: "failed"));
                return null;
            }

            lock (_gate) _transport ??= new PreviewTransport(OnTold);
            _transport?.Offer(Viewer, parameters.ConnectionId, parameters.Sdp, parameters.Hdr, [], parameters.RelayOnly);
            return null;
        });
        methods.Add<RemotePreviewCandidateParams, object?>(capability, RemotePlaybackMethods.Candidate, (_, parameters, _) =>
        {
            _transport?.AddCandidate(Viewer, parameters.ConnectionId, parameters.Candidate, parameters.SdpMid ?? "0");
            return Task.FromResult<object?>(null);
        });
        methods.Add<RemotePlaybackParams, object?>(capability, RemotePlaybackMethods.Close, (_, _, _) =>
        {
            Asked.Enqueue("close");
            _transport?.Remove(Viewer);
            return Task.FromResult<object?>(null);
        });
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _transport, null) is { } transport) await transport.DisposeAsync();
    }

    // The other computer tells of a change before it answers.
    private Task<RemotePlaybackState> ChangeAsync(string asked, Action change)
    {
        Asked.Enqueue(asked);
        lock (_gate)
        {
            change();
            _methods.Notify(RemotePlaybackMethods.Capability, RemotePlaybackMethods.Changed, State);
            return Task.FromResult(State);
        }
    }

    private void OnTold(PreviewTransportEvent told)
    {
        RemotePreviewSignal? signal = told.Kind switch
        {
            PreviewTransportEventKind.Answer => new(_getProject(), RemotePreviewSignalType.Answer, told.ConnectionId, Sdp: told.Value),
            PreviewTransportEventKind.Candidate => new(_getProject(), RemotePreviewSignalType.Candidate, told.ConnectionId, Candidate: told.Value, SdpMid: told.Mid),
            PreviewTransportEventKind.State => new(_getProject(), RemotePreviewSignalType.State, told.ConnectionId, State: told.Value),
            _ => null,
        };
        if (signal is not null) Tell(signal);
        IsConnected |= signal is { State: "connected" };
        // Whoever comes gets the last picture, and once more when it was lost.
        if (!IsSlow && (told.Kind == PreviewTransportEventKind.KeyFrame || signal is { State: "connected" })) _ = Task.Run(() => SendPicture(_last));
    }

    private void Tell(RemotePreviewSignal signal) => _methods.Notify(RemotePlaybackMethods.Capability, RemotePlaybackMethods.Signal, signal);

    // ---- what happens over there

    private void Change(Action change)
    {
        lock (_gate)
        {
            change();
            _methods.Notify(RemotePlaybackMethods.Capability, RemotePlaybackMethods.Changed, State);
        }
    }

    // It has come to the end of the scene, and stops there.
    public void End() => Change(() => (IsPlaying, Position) = (false, Duration - 1 / 30.0));

    // Somebody has made the scene longer or shorter.
    public void ChangeDuration(double seconds) => Change(() => Duration = seconds);

    // The connection is lost, as when a cable is pulled out.
    public void Disconnect() => _transport?.Remove(Viewer);

    // Tells that whatever connection there is does not hold.
    public void Lose() => Tell(new RemotePreviewSignal(_getProject(), RemotePreviewSignalType.State, State: "failed"));

    // Its encoder has stopped, for example. component is what it lacks for that.
    public void Fail(string message, string? component = null)
        => Tell(new RemotePreviewSignal(_getProject(), RemotePreviewSignalType.Error, Message: message, Component: component));

    // One that needs no other, a thirtieth of a second after the one before it. Whoever decodes it finds the number in its second byte.
    public void SendPicture(byte number)
    {
        lock (_gate) _transport?.SendMedia([0x10, _last = number, .. new byte[100]], _time += 3000, video: true);
    }
}
