using System.Diagnostics;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using NAudio.Wave;

namespace Beutl.Editor.Services.Narration;

internal enum NarrationEnd
{
    // The user stopped it.
    Stopped,
    // The microphone was unplugged.
    Disconnected,
    // The file could not be written any further.
    WriteFailed,
}

// A recording that has ended. Length is null when there is nothing in it, and there is no file then.
internal sealed record NarrationTake(string File, TimeSpan? Length, NarrationEnd End)
{
    // The voice was louder than what the microphone can take, so that it is distorted.
    public bool IsClipped { get; init; }
}

/// <summary>
/// Listens to a microphone, tells how loud it is, and writes what is said from a moment on into a WAV file. The moment can have been a
/// little while ago, as when playback began is known only afterwards. A thread of its own does the work; the members can be used from
/// any other one.
/// </summary>
internal sealed class NarrationRecorder : IDisposable
{
    // How far back the beginning can lie.
    private static readonly TimeSpan s_memory = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(10);
    // A program that ends without a word leaves a file that can be read up to here.
    private static readonly TimeSpan s_flushInterval = TimeSpan.FromSeconds(1);
    // The quiet between two peaks of the meter.
    private static readonly TimeSpan s_levelLength = TimeSpan.FromMilliseconds(50);
    // Nothing that is plugged in is this quiet (-100 dB), however quiet the room is.
    private const float Silence = 0.00001f;
    private const int PeaksPerSecond = 100;
    // So many samples in a row at the limit have lost what was above it. One alone can be there by chance.
    private const int ClippedSamples = 3;
    private const float Limit = 0.999f;

    private readonly ILogger _logger = Log.CreateLogger<NarrationRecorder>();
    private readonly IMicrophoneInput _input;
    private readonly TimeProvider _time;
    private readonly int _rate;
    private readonly Lock _sync = new();
    private readonly Thread _worker;
    private readonly TaskCompletionSource<NarrationTake> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // The last samples, in a ring.
    private readonly float[] _memory;
    private readonly List<float> _peaks = [];
    private volatile bool _stops;

    // Of the worker, and under _sync where others read them.
    private long _read;
    private double? _origin;
    private float _level;
    private long _levelAt;
    private long _lastHeard;
    private string? _file;
    private WaveFileWriter? _writer;
    private long _first;
    private long _written;
    private long _flushed;
    private float _peak;
    private int _atLimit;
    private bool _isClipped;
    private NarrationEnd _end;
    private bool _isWriting;

    public NarrationRecorder(IMicrophoneInput input, TimeProvider? time = null)
    {
        _input = input;
        _time = time ?? TimeProvider.System;
        _rate = input.SampleRate;
        _memory = new float[(int)(s_memory.TotalSeconds * _rate)];
        _worker = new Thread(Work) { IsBackground = true, Name = "Narration", Priority = ThreadPriority.AboveNormal };
        _worker.Start();
    }

    // How loud it is now, from 0 to 1. Above that the sound is cut off.
    public float Level
    {
        get
        {
            lock (_sync) return _level;
        }
    }

    // For how long nothing at all has come from the microphone.
    public TimeSpan SilentFor
    {
        get
        {
            lock (_sync) return TimeSpan.FromSeconds((_read - _lastHeard) / (double)_rate);
        }
    }

    // How much has been written.
    public TimeSpan Written
    {
        get
        {
            lock (_sync) return TimeSpan.FromSeconds(_written / (double)_rate);
        }
    }

    // Completes when the recording has ended, whoever ended it, or the microphone is gone before one began.
    public Task<NarrationTake> Ended => _ended.Task;

    // The loudest sample of each hundredth of a second of the recording, from the given one on.
    public float[] GetPeaks(int from)
    {
        lock (_sync) return from < _peaks.Count ? [.. _peaks[from..]] : [];
    }

    // Writes to file what is heard from the moment on, which is a timestamp of the time provider.
    public void Begin(string file, long moment)
    {
        lock (_sync)
        {
            if (_file is not null) throw new InvalidOperationException("It records already.");

            // Until the first samples come, they are taken to come now.
            double origin = _origin ?? Seconds(_time.GetTimestamp());
            _first = Math.Max((long)Math.Round((Seconds(moment) - origin) * _rate), Math.Max(0, _read - _memory.Length));
            _file = file;
        }
    }

    // Ends the recording with what has been heard until now.
    public void Stop() => _stops = true;

    private double Seconds(long timestamp) => timestamp / (double)_time.TimestampFrequency;

    private void Work()
    {
        float[] buffer = new float[_rate];
        try
        {
            while (true)
            {
                bool stops = _stops;
                int count = _input.Read(buffer);
                if (count > 0) Take(buffer.AsSpan(0, count));
                if (stops) break;

                if (count == 0 && !_input.IsConnected)
                {
                    _end = NarrationEnd.Disconnected;
                    break;
                }

                Thread.Sleep(s_interval);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The recording ended early.");
            _end = _isWriting ? NarrationEnd.WriteFailed : NarrationEnd.Disconnected;
        }

        Finish();
    }

    private void Take(ReadOnlySpan<float> samples)
    {
        long now = _time.GetTimestamp();
        lock (_sync)
        {
            // Samples come in blocks, some time after they were heard. The block that waited the least tells best when the first
            // sample was heard, so the others do not count.
            double origin = Seconds(now) - ((_read + samples.Length) / (double)_rate);
            _origin = _origin is { } known ? Math.Min(known, origin) : origin;

            foreach (float sample in samples)
            {
                float loudness = Math.Abs(sample);
                if (loudness > Silence) _lastHeard = _read;
                if (loudness >= _level || _read - _levelAt > s_levelLength.TotalSeconds * _rate)
                {
                    _level = loudness;
                    _levelAt = _read;
                }

                _memory[_read++ % _memory.Length] = sample;
            }
        }

        if (_file is null) return;

        _isWriting = true;
        Write();
        _isWriting = false;
    }

    // Writes what is there from the beginning of the recording on.
    private void Write()
    {
        long next = Math.Max(_first + _written, _read - _memory.Length);
        if (next >= _read) return;

        if (_writer is null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            _writer = new WaveFileWriter(new FileStream(_file!, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read), new WaveFormat(_rate, 24, 1));
        }

        for (; next < _read; next++)
        {
            float sample = _memory[next % _memory.Length];
            _writer.WriteSample(Math.Clamp(sample, -1, 1));
            _peak = Math.Max(_peak, Math.Abs(sample));
            _atLimit = Math.Abs(sample) >= Limit ? _atLimit + 1 : 0;
            _isClipped |= _atLimit >= ClippedSamples;
            lock (_sync)
            {
                if (++_written % (_rate / PeaksPerSecond) != 0) continue;

                _peaks.Add(_peak);
                _peak = 0;
            }
        }

        if (_written - _flushed < s_flushInterval.TotalSeconds * _rate) return;

        _flushed = _written;
        _writer.Flush();
    }

    private void Finish()
    {
        TimeSpan? length = _written > 0 ? Written : null;
        try
        {
            _input.Dispose();
            _writer?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The end of the recording could not be written.");
            _end = NarrationEnd.WriteFailed;
            // The header tells of what was written with the last flush.
            length = _flushed > 0 ? TimeSpan.FromSeconds(_flushed / (double)_rate) : null;
        }

        _ended.TrySetResult(new NarrationTake(_file ?? "", length, _end) { IsClipped = _isClipped });
    }

    public void Dispose()
    {
        Stop();
        if (Thread.CurrentThread != _worker) _worker.Join(TimeSpan.FromSeconds(2));
    }
}
