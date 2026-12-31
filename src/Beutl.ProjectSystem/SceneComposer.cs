using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl;

public sealed class SceneComposer : Composer
{
    private readonly SceneCompositor _compositor;
    private readonly bool _isEmbedded;
    private MediaTime? _nextOutputTime;
    private MediaTime _nextInputTime;
    private MediaTime _inputBlockDuration;
    private MediaTime _playbackEnd;
    private int _playbackLatency;
    private int _playbackVersion;
    private int? _playbackGeneration;
    private CompositionEligibility? _drainEligibility;
    private bool _hasComposed;
    private AudioBuffer? _inputBuffer;
    private int _inputPosition;
    private int _leadingSamples;
    private int _cachedLatencyVersion;
    private long _cachedLatencyDecodersVersion;
    private TimeRange _cachedLatencyRange;
    private int _cachedLatency;
    private bool _hasCachedLatency;
    private bool _disposing;

    public SceneComposer(
        Scene scene,
        SceneRenderServices services,
        bool disableResourceShare = false,
        bool forceOriginalSource = false)
    {
        ArgumentNullException.ThrowIfNull(services);

        _compositor = new SceneCompositor(scene, services)
        {
            DisableResourceShare = disableResourceShare,
            ForceOriginalSource = forceOriginalSource,
        };
    }

    public SceneCompositor Compositor => _compositor;

    // SceneSound.Resource owns the compositor and its inherited rendering conditions.
    internal SceneComposer(SceneCompositor compositor)
    {
        _compositor = compositor;
        _isEmbedded = true;
        ClampsToFullScale = false;
    }

    internal bool HasCompensatedPlayback => _playbackLatency > 0;

    public AudioBuffer? Compose(TimeRange timeRange)
    {
        if (_playbackLatency > 0)
            InvalidateCache();
        DiscardInputBuffer();
        _nextOutputTime = null;
        _playbackLatency = 0;
        return ComposeRaw(timeRange, playbackLatency: null);
    }

    // A loop's first slice after a wrap can be a few samples long, so the loop passes its buffer length.
    internal AudioBuffer? ComposePlayback(TimeRange range, MediaTime sceneEnd, int? generation = null,
        MediaTime? inputBlockDuration = null)
    {
        if (range.Duration == MediaTime.Zero)
            return new AudioBuffer(SampleRate, ChannelLayout.ChannelCount, 0);

        int version = _compositor.PlaybackVersion;
        bool continuous = _nextOutputTime is { } next && IsContiguous(next, range.Start)
            && _playbackEnd == sceneEnd && _playbackVersion == version && _playbackGeneration == generation;
        // Advance the output cursor only on success, so a failed read restarts the sequence.
        _nextOutputTime = null;
        if (!continuous)
        {
            DiscardInputBuffer();
            if (_playbackLatency > 0)
            {
                InvalidateCache();
                _hasComposed = false;
            }
            _nextInputTime = range.Start;
            _inputBlockDuration = inputBlockDuration ?? range.Duration;
            _playbackEnd = sceneEnd;
            _playbackVersion = version;
            _playbackGeneration = generation;
            _drainEligibility = null;
            _playbackLatency = range.Start < sceneEnd
                ? ComputePlaybackLatency(TimeRange.FromRange(range.Start, sceneEnd), range)
                : 0;

            // An output seek can land at the previous input cursor. Starting with fresh
            // graphs also drops any delay history in that case.
            if (_playbackLatency > 0 && _hasComposed)
                InvalidateCache();
            _leadingSamples = _playbackLatency;
        }

        AudioBuffer? result = _playbackLatency > 0 ? ReadAligned(range) : ComposeRaw(range, playbackLatency: 0);
        if (result != null)
            _nextOutputTime = range.End;
        return result;
    }

    // A window that no later request continues reads on past its end only as far as the latency of what it reads: a
    // lookahead then sees the sound that follows the window, and nothing further is built.
    internal AudioBuffer? ComposeWindow(TimeRange range, MediaTime sceneEnd)
    {
        for (int latency = 0; ;)
        {
            MediaTime past = range.End + AudioProcessContext.GetDurationForSampleCount(latency, SampleRate);
            MediaTime end = past < sceneEnd ? past : sceneEnd;
            int found = range.Start < end
                ? ComputePlaybackLatency(TimeRange.FromRange(range.Start, end), range)
                : 0;
            if (found <= latency)
                return ComposePlayback(range, end);

            latency = found;
        }
    }

    private int ComputePlaybackLatency(TimeRange scanRange, TimeRange? immediateRange)
    {
        int version = _compositor.PlaybackVersion;
        long decodersVersion = _compositor.Decoders?.Version ?? 0;
        if (_hasCachedLatency
            && _cachedLatencyVersion == version
            && _cachedLatencyDecodersVersion == decodersVersion
            && _cachedLatencyRange == scanRange)
        {
            return _cachedLatency;
        }

        int latency = _compositor.ComputePlaybackLatency(
            this, scanRange, immediateRange, _isEmbedded, Substitute?.Invoke(scanRange.Start));
        _cachedLatencyVersion = version;
        _cachedLatencyDecodersVersion = decodersVersion;
        _cachedLatencyRange = scanRange;
        _cachedLatency = latency;
        _hasCachedLatency = true;
        return latency;
    }

    private AudioBuffer? ReadAligned(TimeRange range)
    {
        int sampleCount = AudioProcessContext.GetSampleCount(range, SampleRate);
        var output = new AudioBuffer(SampleRate, ChannelLayout.ChannelCount, sampleCount);
        AudioBuffer? input = Interlocked.Exchange(ref _inputBuffer, null);
        int position = _inputPosition;
        try
        {
            for (int written = 0; written < sampleCount;)
            {
                if (input == null)
                {
                    input = ReadInputBlock(Math.Max(_leadingSamples, sampleCount - written));
                    if (input == null)
                    {
                        output.Dispose();
                        return null;
                    }
                    if (input.SampleCount == 0)
                        throw new InvalidOperationException("Audio composition returned an empty input block.");
                    position = 0;
                }

                int skip = Math.Min(_leadingSamples, input.SampleCount - position);
                position += skip;
                _leadingSamples -= skip;
                int count = Math.Min(sampleCount - written, input.SampleCount - position);
                for (int ch = 0; ch < output.ChannelCount; ch++)
                {
                    input.GetChannelData(ch).Slice(position, count).CopyTo(output.GetChannelData(ch)[written..]);
                }

                position += count;
                written += count;
                if (position == input.SampleCount)
                {
                    input.Dispose();
                    input = null;
                }
            }

            _inputPosition = position;
            Volatile.Write(ref _inputBuffer, input);
            input = null;
            // The editor can replace and dispose its composer while a read is in progress.
            if (Volatile.Read(ref _disposing))
                DiscardInputBuffer();
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            input?.Dispose();
        }
    }

    private AudioBuffer? ReadInputBlock(int drainSamples)
    {
        // Keep the input block boundaries intact and skip the delay in samples, so the
        // effects stay contiguous and the source's sample-time rounding is unchanged.
        if (_nextInputTime < _playbackEnd)
        {
            MediaTime remaining = _playbackEnd - _nextInputTime;
            MediaTime duration = remaining < _inputBlockDuration ? remaining : _inputBlockDuration;
            return ComposeRaw(new TimeRange(_nextInputTime, duration), _playbackLatency);
        }

        var tailRange = new TimeRange(_nextInputTime, AudioProcessContext.GetDurationForSampleCount(drainSamples, SampleRate));
        AudioBuffer? result = Flush(tailRange, _drainEligibility);
        _nextInputTime = tailRange.End;
        return result;
    }

    private void DiscardInputBuffer() => Interlocked.Exchange(ref _inputBuffer, null)?.Dispose();

    internal CompositionFrame EvaluateFrame(TimeRange timeRange)
        => _compositor.EvaluateAudio(timeRange, null, Substitute?.Invoke(timeRange.Start));

    private AudioBuffer? ComposeRaw(TimeRange timeRange, int? playbackLatency)
    {
        MasterGain = _compositor.Scene.MasterGain;
        CompositionFrame frame = EvaluateFrame(timeRange);
        _hasComposed = true;
        AudioBuffer? result = base.Compose(timeRange, frame, playbackLatency);
        _drainEligibility = frame.Eligibility;
        _nextInputTime = timeRange.End;
        return result;
    }

    // Closes the files that were read, for a composer that waits for the next edit. It still counts the edits.
    internal void ReleaseSources()
    {
        DiscardInputBuffer();
        _nextOutputTime = null;
        InvalidateCache();
        _compositor.ReleaseResources();
    }

    protected override void OnDispose(bool disposing)
    {
        if (disposing)
        {
            Volatile.Write(ref _disposing, true);
            DiscardInputBuffer();
        }
        base.OnDispose(disposing);
        if (disposing && !_isEmbedded)
            _compositor.Dispose();
    }
}
