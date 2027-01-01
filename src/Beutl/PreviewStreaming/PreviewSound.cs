using System.Diagnostics;
using System.Runtime.Versioning;
using Beutl.Audio;
using Beutl.Audio.Platforms.XAudio2;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.Logging;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;
using AudioContext = Beutl.Audio.Platforms.OpenAL.AudioContext;

namespace Beutl.PreviewStreaming;

// Plays the sound of a stream, in step with its pictures: each sample is heard when the clock of the track says that it is due. The sound
// device is open only while there is sound.
internal sealed class PreviewSound(RtpClock clock, Func<TimeSpan> now, Func<PreviewSoundDevice>? open = null) : IAsyncDisposable
{
    private const int Rate = PreviewEncodingFormat.SampleRate;
    private const int Channels = PreviewEncodingFormat.AudioChannels;
    // A device takes two of these. Shorter ones run out when this computer is busy.
    internal const int BufferSamples = Rate * 60 / 1000;
    private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(10);
    // Without anything new for so long, the sound is over.
    private static readonly TimeSpan s_silence = TimeSpan.FromSeconds(1);
    // The clocks of the device and of the other computer drift apart. Going after them all the time would be heard.
    private const int Tolerance = Rate * 50 / 1000;

    private readonly ILogger _logger = Log.CreateLogger<PreviewSound>();
    private readonly Func<PreviewSoundDevice> _open = open ?? PreviewSoundDevice.Open;
    private readonly object _gate = new();
    // By the time of its first sample.
    private readonly SortedDictionary<long, float[]> _samples = [];
    private CancellationTokenSource? _playing;
    private Task _loop = Task.CompletedTask;
    private TimeSpan _lastAdded;
    private bool _hasFailed;
    private bool _isDisposed;

    // samples are interleaved. time is that of the first one, on the clock of the track.
    public void Add(long time, float[] samples)
    {
        lock (_gate)
        {
            if (_isDisposed || _hasFailed || samples.Length == 0) return;

            _samples[time] = samples;
            _lastAdded = now();
            if (_playing is not null) return;

            var playing = _playing = new CancellationTokenSource();
            Task last = _loop;
            _loop = Task.Run(() => PlayAsync(last, playing));
        }
    }

    // What has come is not played any more, as when the playhead jumps.
    public void Stop()
    {
        lock (_gate)
        {
            _samples.Clear();
            _playing?.Cancel();
            _playing = null;
        }
    }

    private async Task PlayAsync(Task last, CancellationTokenSource playing)
    {
        await last.ConfigureAwait(false);
        try
        {
            CancellationToken token = playing.Token;
            token.ThrowIfCancellationRequested();
            using PreviewSoundDevice device = _open();
            IAudioSink sink = device.Sink;
            long queued = 0, next = -1;
            bool hasStarted = false;
            try
            {
                for (int fresh = sink.BufferCount; !token.IsCancellationRequested;)
                {
                    for (int free = fresh > 0 ? fresh : sink.ProcessedBufferCount; free > 0; free--)
                    {
                        TimeSpan heard = now() + TimeSpan.FromSeconds((double)Math.Max(0, queued - sink.PlayedSamples) / Rate);
                        long due = clock.GetTime(heard);
                        if (next < 0 || Math.Abs(next - due) > Tolerance) next = due;
                        using AudioBuffer buffer = Take(next);
                        if (fresh > 0) sink.QueueBuffer(buffer);
                        else sink.RequeueProcessedBuffer(buffer);
                        fresh = Math.Max(0, fresh - 1);
                        next += BufferSamples;
                        queued += BufferSamples;
                    }

                    // The one of Windows says that it plays as soon as it has something to.
                    if (!hasStarted || !sink.IsPlaying) sink.Play();
                    hasStarted = true;
                    if (IsOver(playing)) break;

                    await Task.Delay(s_interval, token).ConfigureAwait(false);
                }
            }
            finally
            {
                sink.Stop();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // Such as a computer without a sound device. The pictures go on.
            _logger.LogWarning(ex, "The sound of a preview on another computer cannot be played.");
            lock (_gate)
            {
                _hasFailed = true;
                _samples.Clear();
                if (_playing == playing) _playing = null;
            }
        }
        finally
        {
            playing.Dispose();
        }
    }

    private bool IsOver(CancellationTokenSource playing)
    {
        lock (_gate)
        {
            if (_playing != playing) return true;
            if (_samples.Count > 0 || now() - _lastAdded < s_silence) return false;

            _playing = null;
            return true;
        }
    }

    // What is missing is silent.
    private AudioBuffer Take(long time)
    {
        var buffer = new AudioBuffer(Rate, Channels, BufferSamples);
        lock (_gate)
        {
            foreach ((long start, float[] samples) in _samples.ToArray())
            {
                long count = samples.Length / Channels;
                if (start >= time + BufferSamples) break;

                long from = Math.Max(start, time), to = Math.Min(start + count, time + BufferSamples);
                for (int channel = 0; channel < Channels; channel++)
                {
                    Span<float> target = buffer.GetChannelData(channel);
                    for (long at = from; at < to; at++) target[(int)(at - time)] = samples[(at - start) * Channels + channel];
                }

                if (start + count <= time + BufferSamples) _samples.Remove(start);
            }
        }

        return buffer;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate) _isDisposed = true;
        Stop();
        await _loop.ConfigureAwait(false);
    }
}

// Where the sound goes on this computer.
internal sealed class PreviewSoundDevice(IAudioSink sink, params IDisposable[] resources) : IDisposable
{
    public IAudioSink Sink => sink;

    public static PreviewSoundDevice Open()
    {
        if (OperatingSystem.IsWindows()) return OpenXAudio2();

        var context = new AudioContext();
        return Create(context, () => new OpenALAudioSink(context, AudioChannelLayout.Stereo));
    }

    [SupportedOSPlatform("windows")]
    private static PreviewSoundDevice OpenXAudio2()
    {
        var context = new XAudioContext();
        return Create(context, () => new XAudio2AudioSink(context, AudioChannelLayout.Stereo, useMultichannelBackend: false));
    }

    private static PreviewSoundDevice Create<TSink>(IDisposable context, Func<TSink> create)
        where TSink : IAudioSink, IDisposable
    {
        try
        {
            TSink sink = create();
            return new PreviewSoundDevice(sink, sink, context);
        }
        catch
        {
            context.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (IDisposable resource in resources) resource.Dispose();
    }
}
