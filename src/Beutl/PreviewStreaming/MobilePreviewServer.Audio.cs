using System.Runtime.InteropServices;
using Beutl.Audio;
using Beutl.Editor.Models;
using Beutl.Extensions.FFmpeg;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.PreviewStreaming;

internal sealed partial class MobilePreviewServer
{
    // In seconds, how late sound may still go out. The first of a playback takes about half as long to be composed.
    private const double LongestAudioLag = 0.2;

    private readonly List<AudioFrameSnapshot> _audio = [];
    private Task _audioTask = Task.CompletedTask;
    private bool _audioReset;
    private long _audioVersion;
    private long? _playbackClockId;
    private double _playbackClockTime;
    private double _playbackClockAt;

    internal void PublishAudio(AudioFrameSnapshot audio)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || audio.PlaybackId == 0) return;
            _audio.RemoveAll(a => a.PlaybackId != audio.PlaybackId);
            _audio.Add(audio);
            int maxBlocks = audio.OutputTime.HasValue ? 32 : 4;
            while (_audio.Count > maxBlocks) _audio.RemoveAt(0);
        }
    }

    internal void PublishStopped()
    {
        lock (_gate)
        {
            _audio.Clear();
            _audioReset = true;
            _audioVersion++;
            if (_latest is { } frame) _latest = frame with { Playing = false };
        }
    }

    // Drops the blocks of the current playback, so the next sample starts at the new playhead.
    internal void ClearAudio()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            _audio.Clear();
            _audioReset = true;
            _audioVersion++;
        }
    }

    // Called with _gate held. Null when the frame belongs to no playback whose clock is known.
    private (double Time, double Clock)? PlaybackClockOf(PendingFrame? frame)
        => frame is not null && _playbackClockId == frame.PlaybackId ? (_playbackClockTime, _playbackClockAt) : null;

    // Anchors a playback's scene time to the media clock. Unlike a video frame, this clock keeps
    // advancing while a frame renders or between low-rate frames, so audio stays on the playhead.
    internal void SetPlaybackClock(long playbackId, double time)
    {
        lock (_gate)
        {
            if (_playbackClockId is { } current && playbackId < current) return;
            _playbackClockId = playbackId;
            _playbackClockTime = time;
            _playbackClockAt = _mediaClock.Elapsed.TotalSeconds;
        }
    }

    private Func<IPreviewEncoder> _createAudioEncoder = static () => new Encoder(new PreviewEncoder(0, 0, false, audio: true));

    private async Task EncodeAudioAsync()
    {
        IPreviewEncoder? encoder = null;
        long nextSample = 0;
        bool isBehind = false;
        // The encoder copies each packet into shared memory before it returns.
        byte[] packet = new byte[PreviewEncodingFormat.BufferBytes(0, 0, hdr: false, audio: true)];
        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds((double)PreviewEncodingFormat.AudioPacketSamples / PreviewEncodingFormat.SampleRate));
        try
        {
            while (isBehind || await timer.WaitForNextTickAsync(_stop.Token))
            {
                isBehind = false;
                double clock = _mediaClock.Elapsed.TotalSeconds;
                bool sampled;
                long playbackId;
                long audioVersion;
                lock (_gate)
                {
                    if (_peers.Count == 0 || _latest is not { } frame) { nextSample = 0; continue; }
                    if (_audioReset)
                    {
                        nextSample = 0;
                        _audioReset = false;
                    }
                    playbackId = frame.PlaybackId;
                    audioVersion = _audioVersion;
                    sampled = SampleCurrentAudio(_audio, frame, clock, ref nextSample,
                        MemoryMarshal.Cast<byte, float>(packet.AsSpan()), PlaybackClockOf(frame));
                }
                // It gets silence before anything plays, as it takes a while to start.
                if (!sampled && encoder is not null) continue;
                encoder ??= _createAudioEncoder();
                byte[] data = await (await encoder.BeginEncodeAsync(packet, false, _stop.Token).ConfigureAwait(false)).ConfigureAwait(false);
                if (!sampled) continue;
                lock (_gate)
                {
                    if (_audioVersion != audioVersion || _latest is not { Playing: true } current
                        || current.PlaybackId != playbackId)
                        continue;
                    uint timestamp = (uint)nextSample;
                    nextSample += PreviewEncodingFormat.AudioPacketSamples;
                    // The version and state check stays under the lock through submission, so a
                    // quality change, pause or seek cannot slip an already-sampled packet out.
                    if (data.Length != 0 && _transport is { } transport)
                        transport.SendMedia(data, timestamp, video: false);
                    // What has waited for the first sound, or for a timer that was late, follows at once.
                    isBehind = (double)nextSample / PreviewEncodingFormat.SampleRate < clock;
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_gate) _audioEncoderNeedsRestart = true;
            Log.CreateLogger<MobilePreviewServer>().LogError(ex, "Could not encode preview audio.");
            OnEncodingFailed(ex);
        }
        finally { encoder?.Dispose(); }
    }

    // Writes one packet into output; false when there is nothing to play, or not yet.
    internal static bool SampleCurrentAudio(IReadOnlyList<AudioFrameSnapshot> blocks, PendingFrame frame,
        double clock, ref long nextSample, Span<float> output, (double Time, double Clock)? playbackClock = null)
    {
        const double rate = PreviewEncodingFormat.SampleRate;
        if (!frame.Playing) { nextSample = 0; return false; }
        // Audio advances between video frames, including at 1 fps. Pause clears the audio blocks
        // and Playing flag; seek/restart selects a different PlaybackId instead of expiring a frame.
        // RTP timestamps advance by one packet (960 samples), independent of timer jitter.
        if (nextSample == 0) nextSample = (long)((playbackClock?.Clock ?? clock) * rate);
        nextSample = Math.Max(nextSample, (long)((clock - LongestAudioLag) * rate));
        // A tick can come early, and one that was missed comes later.
        if (nextSample / rate > clock + PreviewEncodingFormat.AudioPacketSamples / rate / 2) return false;
        double time = playbackClock is { } anchor
            ? anchor.Time + nextSample / rate - anchor.Clock
            : frame.Time + nextSample / rate - frame.Clock;
        return SampleAudio(blocks, frame.PlaybackId, time, output);
    }

    internal static bool SampleAudio(IReadOnlyList<AudioFrameSnapshot> blocks, long playbackId, double time, Span<float> output)
    {
        const int channels = PreviewEncodingFormat.AudioChannels;
        const double rate = PreviewEncodingFormat.SampleRate;
        output.Clear();
        AudioChannelMatrix? fold = null;
        bool found = false;
        for (int i = 0; i < PreviewEncodingFormat.AudioPacketSamples; i++)
        {
            double position = time + i / rate;
            foreach (var block in blocks)
            {
                if (block.PlaybackId != playbackId || block.ChannelCount < 1 || block.SampleRate < 1) continue;
                double offset = (position - (block.OutputTime ?? block.StartTime).ToSeconds()) * block.SampleRate;
                int count = block.Interleaved.Length / block.ChannelCount;
                if (offset < 0 || offset >= count) continue;
                int first = (int)offset, second = Math.Min(first + 1, count - 1);
                float fraction = (float)(offset - first);
                if (block.ChannelCount > 2 && fold?.InputChannelCount != block.ChannelCount)
                    fold = AudioChannelMatrix.Create(AudioChannelLayout.GetDefault(block.ChannelCount), AudioChannelLayout.Stereo);
                for (int channel = 0; channel < channels; channel++)
                {
                    float a, b;
                    if (block.ChannelCount > 2)
                    {
                        a = b = 0;
                        for (int input = 0; input < block.ChannelCount; input++)
                        {
                            float gain = fold!.GetCoefficient(channel, input);
                            if (gain == 0) continue;
                            a += block.Interleaved[first * block.ChannelCount + input] * gain;
                            b += block.Interleaved[second * block.ChannelCount + input] * gain;
                        }
                    }
                    else
                    {
                        int c = Math.Min(channel, block.ChannelCount - 1);
                        a = block.Interleaved[first * block.ChannelCount + c];
                        b = block.Interleaved[second * block.ChannelCount + c];
                    }
                    float sample = a + (b - a) * fraction;
                    output[i * channels + channel] = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
                }
                found = true;
                break;
            }
        }
        return found;
    }
}
