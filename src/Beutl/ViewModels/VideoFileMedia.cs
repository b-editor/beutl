using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.PreviewStreaming;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

// A video file in a scene of its own, which is drawn and heard as the preview of the editor draws and plays an element of that
// file: with the same colors, orientation, loudness and proxies. It has readers of its own, which are closed once it is disposed.
internal sealed class VideoFileMedia : IAsyncDisposable
{
    private static readonly TimeSpan s_poll = TimeSpan.FromMilliseconds(8);

    private readonly ILogger _logger = Log.CreateLogger<VideoFileMedia>();
    private readonly Scene _scene;
    private readonly SceneRenderServices _services;
    private readonly Func<PreviewSoundDevice?> _openSound;
    private readonly object _gate = new();
    // On the render thread. The first keeps the reader, and the second draws at another size.
    private SceneRenderer? _renderer;
    private SceneRenderer? _scaled;
    private SceneComposer? _composer;
    private Run? _run;
    private Task _runs = Task.CompletedTask;
    private Task _drawing = Task.CompletedTask;
    private Task? _closing;
    private int? _wanted;
    private bool _isDrawing;
    private float _scale = 1;

    private VideoFileMedia(
        string path, SceneRenderServices services, Func<PreviewSoundDevice?> openSound, PixelSize size, Rational rate, int frames,
        bool hasSound, int sampleRate)
    {
        Path = path;
        _services = services;
        _openSound = openSound;
        FrameSize = size;
        FrameRate = rate;
        FrameCount = frames;
        HasSound = hasSound;
        SampleRate = sampleRate;
        MediaTime length = MediaTime.FromFrames(frames, rate);
        var video = new SourceVideo { Source = { Value = VideoSource.Open(path) }, FrameFit = { Value = InitialFrameFit.Video } };
        Element[] elements = hasSound
            ? [CreateElement(video, length, 0), CreateElement(new SourceSound { Source = { Value = SoundSource.Open(path) } }, length, 1)]
            : [CreateElement(video, length, 0)];
        _scene = DetachedScene.Create("beutl-video-preview", "preview.scene", size, length, elements);
        _scene.FrameRate.Value = rate;
        _scene.SampleRate.Value = sampleRate;
    }

    public string Path { get; }

    public PixelSize FrameSize { get; }

    public Rational FrameRate { get; }

    public int FrameCount { get; }

    public bool HasSound { get; }

    private int SampleRate { get; }

    private MediaTime End => MediaTime.FromFrames(FrameCount, FrameRate);

    // Called on another thread with a frame that was drawn, which the receiver owns.
    public event Action<int, Ref<Bitmap>>? Drawn;

    // Off the UI thread. Null when the file has no pictures.
    public static VideoFileMedia? Open(
        string path, DecoderRegistry decoders, SceneRenderServices services, int sampleRate, Func<PreviewSoundDevice?> openSound)
    {
        using VideoSource.Resource video = VideoSource.Open(path)
            .ToResource(new CompositionContext(MediaTime.Zero) { Decoders = decoders, DisableResourceShare = true });
        if (video.IsOffline || video.MediaReader is not { } reader || video.FrameRate is not { Numerator: > 0, Denominator: > 0 } rate
            || video.LogicalFrameSize is not { Width: > 0, Height: > 0 } size)
        {
            return null;
        }

        long frames = reader.VideoInfo.NumFrames > 0 ? reader.VideoInfo.NumFrames : video.Duration.ToFrame(rate, MidpointRounding.AwayFromZero);
        if (frames <= 0) return null;

        bool hasSound;
        using (MediaReader? probe = decoders.OpenMediaFile(path, new MediaOptions(MediaMode.AudioVideo)))
            hasSound = probe is { HasAudio: true };
        return new VideoFileMedia(path, services, openSound, size, rate, (int)Math.Min(frames, int.MaxValue), hasSound, sampleRate);
    }

    private static Element CreateElement(EngineObject content, MediaTime length, int layer)
    {
        var element = new Element { Length = { Value = length }, ZIndex = { Value = layer } };
        element.AddObject(content);
        return element;
    }

    // The room that the frames have on the screen, in pixels. True when they are drawn at another size from now on.
    public bool FitInto(Size room)
    {
        if (room.Width <= 0 || room.Height <= 0) return false;

        float scale = RenderScale.FitToPreviewer.ResolveOutputScale(FrameSize, room);
        return Interlocked.Exchange(ref _scale, scale) != scale;
    }

    // Of several frames that are asked for while one is drawn, only the last is drawn next.
    public void Show(int frame)
    {
        lock (_gate)
        {
            if (_closing is not null) return;

            _wanted = frame;
            if (_isDrawing) return;

            _isDrawing = true;
            Task before = _runs;
            _drawing = Task.Run(() => DrawWantedAsync(before));
        }
    }

    private async Task DrawWantedAsync(Task before)
    {
        await before.ConfigureAwait(false);
        while (true)
        {
            int frame;
            lock (_gate)
            {
                if (_wanted is not { } wanted || _closing is not null)
                {
                    _isDrawing = false;
                    return;
                }

                (frame, _wanted) = (wanted, null);
            }

            try
            {
                await DrawAsync(frame).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not draw a frame of a video file.");
            }
        }
    }

    private async Task DrawAsync(int frame)
    {
        Bitmap picture = await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            float scale = Volatile.Read(ref _scale);
            if (_renderer is null)
            {
                _renderer = new SceneRenderer(
                    _scene, _services, RenderIntent.Preview, scale, disableResourceShare: true, maxWorkingScale: WorkingScaleCeiling.Preview(scale))
                {
                    CacheOptions = RenderCacheOptions.Disabled,
                };
            }

            SceneRenderer renderer = _scaled ?? _renderer;
            if (renderer.OutputScale != scale)
            {
                _scaled?.Dispose();
                _scaled = _renderer.OutputScale == scale ? null : new SceneRenderer(_renderer, scale, WorkingScaleCeiling.Preview(scale));
                renderer = _scaled ?? _renderer;
            }

            renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromFrames(frame, FrameRate), FrameRate));
            return renderer.Snapshot();
        }).ConfigureAwait(false);

        Ref<Bitmap> drawn = Ref<Bitmap>.Create(picture);
        if (Drawn is { } receiver) receiver(frame, drawn);
        else drawn.Dispose();
    }

    // Plays from a frame to the end of first, and then the ranges that next gives, until it gives none. next and ended are called on
    // another thread; ended only when the playback came to its end.
    public void Play(PlaybackRange first, Func<PlaybackRange?> next, Action ended)
    {
        lock (_gate)
        {
            if (_closing is not null) return;

            _run?.Stop();
            _wanted = null;
            var run = _run = new Run();
            Task before = Task.WhenAll(_runs, _drawing);
            _runs = Task.Run(() => RunAsync(run, before, new LoopPlayback(first, FrameRate, SampleRate, next), ended));
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            _run?.Stop();
            _run = null;
        }
    }

    private async Task RunAsync(Run run, Task before, LoopPlayback passes, Action ended)
    {
        CancellationToken token = run.Token;
        var clock = new AudioPlaybackClock();
        Task sound = Task.CompletedTask;
        try
        {
            await before.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            sound = HasSound ? Task.Run(() => PlaySoundAsync(passes, clock, token)) : Task.CompletedTask;
            if (!HasSound) clock.SignalStarted();
            await clock.StartedTask.WaitAsync(token).ConfigureAwait(false);

            long started = Stopwatch.GetTimestamp();
            MediaTime heard = MediaTime.Zero;
            int shown = -1;
            long planned = 0;
            while (!token.IsCancellationRequested)
            {
                // The pictures follow the sound. Without one, or once the device has stopped, the time goes on by itself.
                if (clock.GetTime() is { } time)
                {
                    heard = time;
                    started = Stopwatch.GetTimestamp();
                }

                MediaTime elapsed = heard + MediaTime.FromTimeSpan(Stopwatch.GetElapsedTime(started));
                if (sound.IsCompleted) PlanPasses(passes, elapsed, ref planned);
                if (passes.EndTime is { } end && elapsed >= end)
                {
                    ended();
                    return;
                }

                int position = passes.GetPosition(elapsed, out LoopPlayback.Pass pass);
                // Frames that come too late are left out, as the next one is whichever is due then.
                if (position != shown && position < pass.EndPosition)
                {
                    shown = position;
                    await DrawAsync(pass.GetFrame(position)).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(s_poll, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not play a video file.");
            if (!token.IsCancellationRequested) ended();
        }
        finally
        {
            run.Stop();
            await sound.ConfigureAwait(false);
        }
    }

    // The sound plans what comes next. Without it, this does, by composing nothing up to now.
    private void PlanPasses(LoopPlayback passes, MediaTime elapsed, ref long planned)
    {
        for (; passes.EndTime is null; planned++)
        {
            MediaTime at = MediaTime.FromSamples(planned * (SampleRate / 10), SampleRate);
            if (at > elapsed) return;

            passes.ComposeAudio(at, 1, static (_, _) => null).Dispose();
        }
    }

    private async Task PlaySoundAsync(LoopPlayback passes, AudioPlaybackClock clock, CancellationToken token)
    {
        try
        {
            if (_openSound() is not { } device) return;

            using (device)
            {
                SceneComposer composer = _composer ??= new SceneComposer(_scene, _services, disableResourceShare: true)
                {
                    SampleRate = SampleRate,
                    ChannelLayout = AudioChannelLayout.Stereo,
                };
                await new AudioSinkRefillLoop
                {
                    Sink = device.Sink,
                    Clock = clock,
                    StartTime = MediaTime.Zero,
                    SampleRate = SampleRate,
                    BufferDuration = LoopPlayback.BufferDuration,
                    RefillInterval = LoopPlayback.PollInterval,
                    Compose = time => (passes.ComposeAudio(time, 2, (range, passEnd) => ComposeThread.Dispatcher.Invoke(
                        () => PlayerViewModel.ComposeLoopAudio(composer, range, passEnd, End, 0))), MediaTime.MaxValue),
                    Publish = static (_, _) => { },
                    IsPlaying = () => !token.IsCancellationRequested,
                }.RunAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Such as a computer without a sound device. The pictures go on.
            _logger.LogWarning(ex, "The sound of a video file cannot be played.");
        }
        finally
        {
            clock.Pause();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _run?.Stop();
            _run = null;
            _wanted = null;
            return new ValueTask(_closing ??= CloseAsync(Task.WhenAll(_runs, _drawing)));
        }
    }

    private async Task CloseAsync(Task work)
    {
        await work.ConfigureAwait(false);
        await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            _scaled?.Dispose();
            _renderer?.Dispose();
            _scaled = _renderer = null;
        }).ConfigureAwait(false);
        if (_composer is { } composer)
            await ComposeThread.Dispatcher.InvokeAsync(composer.Dispose).ConfigureAwait(false);
    }

    private sealed class Run
    {
        private readonly CancellationTokenSource _cancellation = new();

        public CancellationToken Token => _cancellation.Token;

        public void Stop() => _cancellation.Cancel();
    }
}
