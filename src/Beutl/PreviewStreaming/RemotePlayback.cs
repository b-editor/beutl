using System.Text.Json;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Configuration;
using Beutl.Editor.Models;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;
using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.PreviewStreaming;

// A scene of a loaded project, for a phone to play (#5544).
internal sealed record RemotePlaybackScene(Scene Scene, string Path, SceneRenderServices Services, UIToneMappingOperator ToneMapping);

// A phone's playback of a project (#5544): its own playhead, independent of the desktop's, and the stream that shows it.
// The scene is rendered with a renderer of its own on the render thread, as an agent's render_frame does, so the
// desktop's player, playhead and audio are untouched. Frames are rendered only while a stream is open: one when the
// paused picture changes, and while playing at the stream's frame rate.
internal sealed class RemotePlayback : IAsyncDisposable
{
    // The phone is the one viewer of its stream.
    internal const string ViewerId = "phone";
    private static readonly MediaTime s_audioBlock = MediaTime.FromSeconds(1);
    private static readonly MediaTime s_audioLookahead = MediaTime.FromSeconds(2);

    private readonly ILogger _logger = Log.CreateLogger<RemotePlayback>();
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _audioWake = new(0, 1);
    private readonly Action<RemotePlaybackState> _changed;
    private readonly Action<RemotePreviewSignal> _signal;
    private readonly Action<IRemoteTransport>? _acceptDataChannel;
    private readonly SemaphoreSlim _streamGate = new(1, 1);
    private readonly Task _loop;
    private readonly Task _audioLoop;
    private RemotePlaybackScene _scene;
    private bool _playing;
    // The playhead, in time from the scene's start, at _anchorClock.
    private MediaTime _anchor;
    private TimeSpan _anchorClock;
    private long _playbackId = 1;
    private RemotePlaybackResolution _resolution = RemotePlaybackResolution.Full;
    private RemotePreviewQuality _quality = RemotePreviewQuality.Full;
    private MobilePreviewServer? _server;
    private bool _disposed;
    // Used on the audio loop only; the composer is created and disposed on ComposeThread.
    private SceneComposer? _audioComposer;
    private (Scene Scene, int SampleRate, AudioChannelLayout ChannelLayout, long PlaybackId)? _audioComposerKey;
    private MediaTime _audioNext;
    private long _lastAudioPlaybackId = -1;
    private long _audioEpoch;
    private long _lastAudioEpoch = -1;
    private bool _audioActive;
    private bool _audioFailureLogged;
    // Used on the render thread only.
    private SceneRenderer? _renderer;
    private (Scene Scene, PixelSize Size, float Scale) _rendererKey;

    internal RemotePlayback(string projectId, RemotePlaybackScene scene, Action<RemotePlaybackState> changed,
        Action<RemotePreviewSignal> signal, Action<IRemoteTransport>? acceptDataChannel = null)
    {
        ProjectId = projectId;
        _scene = scene;
        _changed = changed;
        _signal = signal;
        _acceptDataChannel = acceptDataChannel;
        Attach(scene);
        _loop = Task.Run(RunAsync);
        _audioLoop = Task.Run(RunAudioAsync);
    }

    internal string ProjectId { get; }

    internal Scene Scene { get { lock (_gate) return _scene.Scene; } }

    // A frame was rendered and published at this time from the scene's start; for tests.
    internal event Action<MediaTime, Bitmap>? FrameRendered;

    // An audio block was composed at this time from the scene's start; for tests.
    internal event Action<AudioFrameSnapshot>? AudioPublished;

    // Whether the audio loop is actively composing audio now; for tests.
    internal bool IsAudioActive { get { lock (_gate) return _audioActive; } }

    // The playback ID the next audio block carries; for tests.
    internal long PlaybackId { get { lock (_gate) return _playbackId; } }

    // The stream's server once the phone has offered, for tests.
    internal MobilePreviewServer? Server { get { lock (_gate) return _server; } }

    internal string ScenePath { get { lock (_gate) return _scene.Path; } }

    internal RemotePlaybackState State()
    {
        lock (_gate) return StateLocked();
    }

    internal RemotePlaybackState SetScene(RemotePlaybackScene scene)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(scene.Scene, _scene.Scene))
            {
                Detach(_scene);
                Attach(scene);
                _playing = false;
                _anchor = MediaTime.Zero;
                RestartLocked();
            }
            _scene = scene;
        }
        return Changed();
    }

    internal RemotePlaybackState Play()
    {
        lock (_gate)
        {
            if (!_playing)
            {
                var position = PositionLocked();
                // Playing from the last frame starts again from the first.
                _anchor = position >= LastFrameLocked() ? MediaTime.Zero : position;
                _anchorClock = _clock.Elapsed;
                _playing = true;
                RestartLocked();
            }
        }
        return Changed();
    }

    internal RemotePlaybackState Pause()
    {
        lock (_gate) PauseLocked();
        return Changed();
    }

    internal RemotePlaybackState Seek(double seconds)
    {
        if (!double.IsFinite(seconds))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The time must be a number of seconds.");
        lock (_gate)
        {
            _anchor = FrameAtOrBefore(MediaTime.FromSeconds(Math.Max(0, seconds)));
            _anchorClock = _clock.Elapsed;
            RestartLocked();
        }
        return Changed();
    }

    internal RemotePlaybackState Step(int frames)
    {
        lock (_gate)
        {
            PauseLocked();
            Rational rate = _scene.Scene.GetFrameRate();
            long frame = _anchor.ToFrame(rate, MidpointRounding.ToZero) + frames;
            _anchor = FrameAtOrBefore(MediaTime.FromFrames(Math.Max(0, frame), rate));
        }
        return Changed();
    }

    internal RemotePlaybackState SetResolution(RemotePlaybackResolution resolution)
    {
        if (!Enum.IsDefined(resolution))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "Unknown resolution.");
        lock (_gate) _resolution = resolution;
        return Changed();
    }

    internal void SetQuality(RemotePreviewQuality quality)
    {
        if (!Enum.IsDefined(quality))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "Unknown quality.");
        lock (_gate)
        {
            if (_quality == quality) return;
            bool hadAudio = HasAudio(_quality);
            _quality = quality;
            // The server starts again from a key frame at the new settings; a playing stream also renders at its rate.
            _server?.SetQuality(ViewerId, quality);
            // A switch between two qualities with sound leaves the sound playing.
            if (hadAudio != HasAudio(quality))
            {
                _audioEpoch++;
                if (hadAudio) _server?.ClearAudio();
            }
        }
        Changed();
    }

    private static bool HasAudio(RemotePreviewQuality quality) => quality != RemotePreviewQuality.Background;

    // Starts the stream on the first offer; a later offer replaces the peer connection.
    internal async Task OfferAsync(RemotePreviewOfferParams offer, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(offer.ConnectionId) || offer.ConnectionId.Length > 64)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The connection ID must have 1 to 64 characters.");
        if (string.IsNullOrEmpty(offer.Sdp))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The offer has no SDP.");
        var signal = JsonSerializer.SerializeToElement(new
        {
            type = "offer",
            connectionId = offer.ConnectionId,
            sdp = offer.Sdp,
            hdr = offer.Hdr,
            relayOnly = offer.RelayOnly,
            iceServers = (offer.IceServers ?? []).Select(server => new
            {
                urls = server.Urls ?? [],
                username = server.Username,
                credential = server.Credential
            })
        });
        await SignalAsync(signal, start: true, cancellationToken).ConfigureAwait(false);
        Changed();
    }

    internal Task CandidateAsync(RemotePreviewCandidateParams candidate, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(candidate.Candidate))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The candidate is empty.");
        var signal = JsonSerializer.SerializeToElement(new
        {
            type = "candidate",
            connectionId = candidate.ConnectionId,
            candidate = new { candidate = candidate.Candidate, sdpMid = candidate.SdpMid ?? "0" }
        });
        return SignalAsync(signal, start: false, cancellationToken);
    }

    private async Task SignalAsync(JsonElement signal, bool start, CancellationToken cancellationToken)
    {
        await _streamGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MobilePreviewServer? server;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                server = _server;
            }
            if (server is null)
            {
                // A candidate before any offer belongs to nothing.
                if (!start) return;
                server = MobilePreviewServer.StartDirect(ViewerId, (_, message) => OnServerSignal(message));
                if (_acceptDataChannel is { } accept) server.ControlTransportOpened += accept;
                bool disposed;
                lock (_gate)
                {
                    disposed = _disposed;
                    if (!disposed)
                    {
                        _server = server;
                        _audioEpoch++;
                        server.SetQuality(ViewerId, _quality);
                        if (_playing) server.SetPlaybackClock(_playbackId, PositionLocked().ToSeconds());
                    }
                }
                if (disposed)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    throw new ObjectDisposedException(nameof(RemotePlayback));
                }
            }
            await server.SignalAsync(ViewerId, signal, cancellationToken).ConfigureAwait(false);
        }
        finally { _streamGate.Release(); }
        // A new peer needs the paused picture.
        if (start) Wake();
    }

    // The desktop closed the project: the phone's last state shows the playback stopped, then it ends.
    internal Task EndAsync()
    {
        RemotePlaybackState state;
        lock (_gate)
        {
            PauseLocked();
            state = StateLocked() with { IsStreaming = false };
        }
        _changed(state);
        return DisposeAsync().AsTask();
    }

    // Ends the stream; the playhead stays where it is.
    internal async Task CloseStreamAsync()
    {
        MobilePreviewServer? server;
        await _streamGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                server = _server;
                _server = null;
            }
            if (server is not null) await server.DisposeAsync().ConfigureAwait(false);
        }
        finally { _streamGate.Release(); }
        Changed();
    }

    private void OnServerSignal(JsonElement message)
    {
        string? Read(string name) => message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        RemotePreviewSignal? signal = Read("type") switch
        {
            "answer" => new(ProjectId, RemotePreviewSignalType.Answer, Read("connectionId"), Sdp: Read("sdp"),
                Hdr: message.TryGetProperty("hdr", out var hdr) && hdr.ValueKind == JsonValueKind.True),
            "candidate" when message.TryGetProperty("candidate", out var candidate) && candidate.ValueKind == JsonValueKind.Object
                => new(ProjectId, RemotePreviewSignalType.Candidate, Read("connectionId"),
                    Candidate: candidate.TryGetProperty("candidate", out var line) ? line.GetString() : null,
                    SdpMid: candidate.TryGetProperty("sdpMid", out var mid) ? mid.GetString() : null),
            "state" => new(ProjectId, RemotePreviewSignalType.State, Read("connectionId"), State: Read("state")),
            "error" => new(ProjectId, RemotePreviewSignalType.Error, Read("connectionId"), Message: Read("message"), Component: Read("component")),
            // The browser viewer's own messages, such as control results, do not concern the phone.
            _ => null
        };
        if (signal is not null) _signal(signal);
    }

    private RemotePlaybackState Changed()
    {
        RemotePlaybackState state;
        lock (_gate) state = StateLocked();
        Wake();
        _changed(state);
        return state;
    }

    private void Attach(RemotePlaybackScene scene)
    {
        scene.Scene.Edited += OnSceneEdited;
        scene.Scene.FrameSize.ValueChanged += OnFrameSizeChanged;
        scene.Scene.Start.ValueChanged += OnRangeChanged;
        scene.Scene.Duration.ValueChanged += OnRangeChanged;
        if (scene.Services.Fonts is { } fonts) fonts.Changed += OnFontsChanged;
    }

    private void Detach(RemotePlaybackScene scene)
    {
        scene.Scene.Edited -= OnSceneEdited;
        scene.Scene.FrameSize.ValueChanged -= OnFrameSizeChanged;
        scene.Scene.Start.ValueChanged -= OnRangeChanged;
        scene.Scene.Duration.ValueChanged -= OnRangeChanged;
        if (scene.Services.Fonts is { } fonts) fonts.Changed -= OnFontsChanged;
    }

    private void OnSceneEdited(object? sender, EventArgs e)
    {
        // The picture a paused stream shows changed; a playing one renders its next frame anyway.
        Wake();
    }

    // A font was put into the project or taken out of it, so a paused stream shows its text anew.
    private void OnFontsChanged(object? sender, EventArgs e) => Wake();

    // The resolutions the phone chooses from changed, and a paused stream shows the resized picture.
    private void OnFrameSizeChanged(object? sender, PropertyValueChangedEventArgs<PixelSize> e) => Changed();

    // A shorter scene can end before the paused playhead, which then shows its new last frame.
    private void OnRangeChanged(object? sender, PropertyValueChangedEventArgs<MediaTime> e)
    {
        // Kept there, so stepping starts from it and a longer scene later does not move it back.
        lock (_gate)
        {
            if (!_playing) _anchor = PositionLocked();
            else
            {
                // Queued and in-flight blocks were composed for the old scene range.
                _audioEpoch++;
                _server?.ClearAudio();
            }
        }
        Changed();
    }

    private void Wake()
    {
        Wake(_wake);
        Wake(_audioWake);
    }

    private static void Wake(SemaphoreSlim semaphore)
    {
        try
        {
            if (semaphore.CurrentCount == 0) semaphore.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private RemotePlaybackState StateLocked()
    {
        Scene scene = _scene.Scene;
        Rational rate = scene.GetFrameRate();
        var size = scene.FrameSize.Value;
        return new RemotePlaybackState(
            ProjectId,
            _scene.Path,
            _playing,
            PositionLocked().ToSeconds(),
            scene.Duration.Value.ToSeconds(),
            Beutl.Services.RemoteProjectCatalog.RateText(rate),
            _resolution,
            [.. Enum.GetValues<RemotePlaybackResolution>().Select(choice =>
            {
                var (width, height) = ScaledSize(size.Width, size.Height, choice);
                return new RemotePlaybackResolutionChoice(choice, width, height);
            })],
            _quality,
            _server is not null);
    }

    internal static float Scale(RemotePlaybackResolution resolution) => resolution switch
    {
        RemotePlaybackResolution.Half => 0.5f,
        RemotePlaybackResolution.Quarter => 0.25f,
        _ => 1f
    };

    internal static (int Width, int Height) ScaledSize(int width, int height, RemotePlaybackResolution resolution)
    {
        float scale = Scale(resolution);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private MediaTime PositionLocked()
    {
        if (!_playing)
        {
            var last = LastFrameLocked();
            return _anchor > last ? last : _anchor;
        }
        var position = PlayedLocked();
        var end = LastFrameLocked();
        return position > end ? end : position;
    }

    // The playing playhead, not yet clamped to the last frame.
    private MediaTime PlayedLocked() => _anchor + MediaTime.FromSeconds((_clock.Elapsed - _anchorClock).TotalSeconds);

    private void PauseLocked()
    {
        if (!_playing) return;
        _anchor = FrameAtOrBefore(PositionLocked());
        _playing = false;
        _playbackId++;
        _server?.ClearAudio();
    }

    // The playhead jumped to _anchor, so the stream's clock and its queued audio start again from there.
    private void RestartLocked()
    {
        _playbackId++;
        if (_server is not { } server) return;
        server.SetPlaybackClock(_playbackId, _anchor.ToSeconds());
        server.ClearAudio();
    }

    private MediaTime LastFrameLocked() => LastFrame(_scene.Scene);

    internal static TimeRange PlaybackTimeRange(Scene scene) => ExportRange.From(scene);

    internal static MediaTime EvaluateTime(Scene scene, MediaTime time)
    {
        Rational rate = scene.GetFrameRate();
        long frame = time.ToFrame(rate, MidpointRounding.ToZero);
        // Round the absolute frame once so a cut cannot fall a flick after the picture.
        return new ExportFrames(scene, PlaybackTimeRange(scene).Start, rate).TimeOf(frame);
    }

    internal static MediaTime LastFrame(Scene scene)
    {
        Rational rate = scene.GetFrameRate();
        long frames = ExportRange.FrameCount(scene, PlaybackTimeRange(scene), rate);
        return MediaTime.FromFrames(Math.Max(0, frames - 1), rate);
    }

    // The frame at or before time, within the scene.
    private MediaTime FrameAtOrBefore(MediaTime time)
    {
        var frame = time.RoundToFrame(_scene.Scene.GetFrameRate(), MidpointRounding.ToZero);
        var last = LastFrameLocked();
        return frame > last ? last : frame < MediaTime.Zero ? MediaTime.Zero : frame;
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                MobilePreviewServer? server;
                RemotePlaybackScene scene;
                MediaTime time, next;
                bool playing, ended = false;
                long playbackId;
                float scale;
                lock (_gate)
                {
                    server = _server;
                    scene = _scene;
                    playing = _playing;
                    var position = PositionLocked();
                    var last = LastFrameLocked();
                    if (playing && PlayedLocked() > last)
                    {
                        // The end of the scene pauses on its last frame, as the desktop's player stops there.
                        _anchor = last;
                        _playing = playing = false;
                        _playbackId++;
                        ended = true;
                        position = _anchor;
                        server?.ClearAudio();
                    }
                    Rational rate = scene.Scene.GetFrameRate();
                    // One that is only just to come is better than the one before it, as it takes a while to render.
                    time = playing ? (position + EarlyBy(rate)).RoundToFrame(rate, MidpointRounding.ToZero) : position;
                    if (time > last) time = last;
                    playbackId = _playbackId;
                    scale = Scale(_resolution);
                    // As many frames further as the stream needs, so that the steps are even.
                    double sceneRate = rate.ToDouble();
                    double streamRate = server?.Settings.FrameRate ?? sceneRate;
                    next = time + MediaTime.FromFrames((long)Math.Max(1, Math.Ceiling(sceneRate / streamRate - 0.01)), rate) - EarlyBy(rate);
                }
                if (ended)
                {
                    Changed();
                }
                if (server is not null)
                {
                    try
                    {
                        await RenderAndPublishAsync(server, scene, time, scale, playing, playbackId, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not render a frame for a phone.");
                    }
                }
                if (playing) await WaitUntilPlayedAsync(next, playbackId, token).ConfigureAwait(false);
                else await _wake.WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A phone's playback stopped.");
        }
    }

    // How long before its time a frame may be rendered. Timers are not exact.
    private static MediaTime EarlyBy(Rational rate) => MediaTime.FromSeconds(Math.Min(0.01, 0.25 / rate.ToDouble()));

    // Returns early when something changes.
    private async Task WaitUntilPlayedAsync(MediaTime time, long playbackId, CancellationToken token)
    {
        while (true)
        {
            TimeSpan rest;
            lock (_gate) rest = _playing && _playbackId == playbackId ? (time - PlayedLocked()).ToTimeSpan() : TimeSpan.Zero;
            if (rest <= TimeSpan.Zero || await _wake.WaitAsync((int)Math.Ceiling(rest.TotalMilliseconds), token).ConfigureAwait(false)) return;
        }
    }

    private async Task RenderAndPublishAsync(MobilePreviewServer server, RemotePlaybackScene scene, MediaTime time, float scale,
        bool playing, long playbackId, CancellationToken token)
    {
        Bitmap bitmap = await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            // A renderer has the size the scene had when it was made.
            var key = (scene.Scene, scene.Scene.FrameSize.Value, scale);
            if (_renderer is null || _rendererKey != key)
            {
                DisposeRenderer();
                // Its own resources, so the desktop's preview keeps its own.
                _renderer = new SceneRenderer(scene.Scene, scene.Services, RenderIntent.Preview, scale,
                    disableResourceShare: true, maxWorkingScale: WorkingScaleCeiling.Preview(scale));
                // An edit inside a scene this one shows does not raise Scene.Edited.
                _renderer.Compositor.NestedSceneEdited += OnSceneEdited;
                _rendererKey = key;
            }
            _renderer.Render(_renderer.Compositor.EvaluateGraphics(EvaluateTime(scene.Scene, time)));
            return _renderer.Snapshot();
        }, ct: token).ConfigureAwait(false);
        using var image = Ref<Bitmap>.Create(bitmap);
        server.Publish(image, scene.ToneMapping, 0, playing, time.ToSeconds(), playbackId);
        FrameRendered?.Invoke(time, bitmap);
    }

    private async Task RunAudioAsync()
    {
        CancellationToken token = _stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                MobilePreviewServer? server;
                RemotePlaybackScene scene;
                bool active, newPlayback, audioChanged;
                long playbackId;
                long audioEpoch;
                MediaTime position, anchor;
                TimeRange range;
                lock (_gate)
                {
                    playbackId = _playbackId;
                    newPlayback = _lastAudioPlaybackId != playbackId;
                    _lastAudioPlaybackId = playbackId;
                    audioEpoch = _audioEpoch;
                    audioChanged = _lastAudioEpoch != audioEpoch;
                    _lastAudioEpoch = audioEpoch;
                    server = _server;
                    scene = _scene;
                    active = !_disposed && server is not null && server.HasViewer
                        && _playing && HasAudio(_quality);
                    _audioActive = active;
                    position = _playing ? PlayedLocked() : PositionLocked();
                    anchor = _anchor;
                    range = PlaybackTimeRange(scene.Scene);
                }
                if (!active)
                {
                    await DisposeAudioComposerAsync().ConfigureAwait(false);
                    await WaitAudioAsync(token).ConfigureAwait(false);
                    continue;
                }

                int sampleRate = scene.Scene.GetSampleRate();
                AudioChannelLayout layout = scene.Scene.GetChannelLayout();
                var key = (scene.Scene, sampleRate, layout, playbackId);
                if (_audioComposer is null || _audioComposerKey != key || audioChanged)
                {
                    await DisposeAudioComposerAsync().ConfigureAwait(false);
                    try
                    {
                        _audioComposer = await ComposeThread.Dispatcher.InvokeAsync(() =>
                            new SceneComposer(scene.Scene, scene.Services, disableResourceShare: true, forceOriginalSource: true)
                            {
                                SampleRate = sampleRate,
                                ChannelLayout = layout,
                            }, ct: token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        LogAudioFailure(ex, "Could not create a composer for a phone's audio.");
                        await DelayAudioAsync(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
                        continue;
                    }
                    _audioComposerKey = key;
                    _audioNext = newPlayback ? anchor : position;
                }

                if (_audioNext >= range.Duration)
                {
                    await WaitAudioAsync(token).ConfigureAwait(false);
                    continue;
                }
                if (_audioNext >= position + s_audioLookahead)
                {
                    await DelayAudioAsync(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
                    continue;
                }

                MediaTime remaining = range.Duration - _audioNext;
                MediaTime duration = remaining < s_audioBlock ? remaining : s_audioBlock;
                MediaTime blockStart = _audioNext;
                AudioFrameSnapshot? snapshot;
                try
                {
                    snapshot = await ComposeAudioBlockAsync(
                        new TimeRange(range.Start + blockStart, duration), range.End,
                        blockStart, playbackId, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    LogAudioFailure(ex, "Could not compose audio for a phone.");
                    await DisposeAudioComposerAsync().ConfigureAwait(false);
                    await DelayAudioAsync(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
                    continue;
                }
                if (snapshot is null)
                {
                    await DelayAudioAsync(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
                    continue;
                }

                bool published = false;
                lock (_gate)
                {
                    if (!_disposed && server is not null && ReferenceEquals(_server, server) && _playing
                        && HasAudio(_quality) && _playbackId == playbackId
                        && _audioEpoch == audioEpoch)
                    {
                        server.PublishAudio(snapshot);
                        _audioNext = blockStart + duration;
                        published = true;
                    }
                }
                if (published)
                {
                    _audioFailureLogged = false;
                    AudioPublished?.Invoke(snapshot);
                }
                else await DisposeAudioComposerAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A phone's playback audio stopped.");
        }
        finally
        {
            lock (_gate) _audioActive = false;
            await DisposeAudioComposerAsync().ConfigureAwait(false);
        }
    }

    private void LogAudioFailure(Exception exception, string message)
    {
        if (_audioFailureLogged) return;
        _audioFailureLogged = true;
        _logger.LogWarning(exception, message);
    }

    private async Task<AudioFrameSnapshot?> ComposeAudioBlockAsync(TimeRange range, MediaTime sceneEnd,
        MediaTime start, long playbackId, CancellationToken token)
    {
        return await ComposeThread.Dispatcher.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (_audioComposer is not { } composer) return null;
            using AudioBuffer? audio = composer.ComposePlayback(range, sceneEnd);
            if (audio is null || audio.SampleCount == 0) return null;
            var interleaved = new float[audio.SampleCount * audio.ChannelCount];
            AudioConversion.Interleave(audio, interleaved);
            return new AudioFrameSnapshot(interleaved, audio.SampleRate, audio.ChannelCount, start)
            {
                PlaybackId = playbackId
            };
        }, ct: token).ConfigureAwait(false);
    }

    private async Task DisposeAudioComposerAsync()
    {
        SceneComposer? composer = _audioComposer;
        if (composer is null) return;
        _audioComposer = null;
        _audioComposerKey = null;
        try
        {
            await ComposeThread.Dispatcher.InvokeAsync(composer.Dispose).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release a phone's audio composer.");
        }
    }

    private async Task WaitAudioAsync(CancellationToken token)
    {
        try { await _audioWake.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task DelayAudioAsync(TimeSpan delay, CancellationToken token)
    {
        try { await _audioWake.WaitAsync(delay, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    // On the render thread.
    private void DisposeRenderer()
    {
        if (_renderer is null) return;
        _renderer.Compositor.NestedSceneEdited -= OnSceneEdited;
        _renderer.Dispose();
        _renderer = null;
    }

    public async ValueTask DisposeAsync()
    {
        MobilePreviewServer? server;
        RemotePlaybackScene scene;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            server = _server;
            _server = null;
            scene = _scene;
        }
        Detach(scene);
        _stop.Cancel();
        try { await Task.WhenAll(_loop, _audioLoop).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A phone's playback did not stop cleanly.");
        }
        await _streamGate.WaitAsync().ConfigureAwait(false);
        try
        {
            server ??= _server;
            if (server is not null) await server.DisposeAsync().ConfigureAwait(false);
        }
        finally { _streamGate.Release(); }
        await RenderThread.Dispatcher.InvokeAsync(DisposeRenderer).ConfigureAwait(false);
        _stop.Dispose();
    }
}
