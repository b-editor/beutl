using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// A stretch of sound over 0 dB, where the output cuts it off. Peak is its highest sample, with 1 as 0 dB.
internal readonly record struct ClippingRange(MediaTime Start, MediaTime End, float Peak)
{
    // Peaks that are nearer than this look and sound like one place.
    private static readonly MediaTime s_gap = MediaTime.FromSeconds(0.1);

    public double PeakDb => 20 * Math.Log10(Peak);

    // The ranges start in order. One that is near the last becomes part of it.
    public static void Append(List<ClippingRange> ranges, ClippingRange range)
    {
        if (ranges.Count > 0 && ranges[^1] is var last && range.Start - last.End < s_gap)
        {
            ranges[^1] = new ClippingRange(
                last.Start, range.End > last.End ? range.End : last.End, Math.Max(last.Peak, range.Peak));
        }
        else
        {
            ranges.Add(range);
        }
    }
}

// What is over 0 dB in one block of a scene: in the mix, in times of the scene, and in each sound alone, in times from its start, so
// that it stays in its place when the sound is moved.
internal sealed class ClippingBlock
{
    public static readonly ClippingBlock Empty = new();

    public List<ClippingRange> Mix { get; } = [];

    public Dictionary<Sound, List<ClippingRange>> Sounds { get; } = new(ReferenceEqualityComparer.Instance);
}

// Finds what is over 0 dB in a scene, one block after the other. It is made and disposed on the UI thread, whose edits it counts, and
// measures on the compose thread.
internal sealed class ClippingScanner : IDisposable
{
    // Less would read "+0.0 dB".
    private const double LeastDb = 0.05;
    private const int WindowsPerSecond = 100;

    private readonly Scene _scene;
    private readonly SceneComposer _composer;
    // The composer reads ahead of what it is asked for when an effect needs to, so blocks after this one can have begun.
    private readonly Dictionary<long, ClippingBlock> _begun = [];
    private MediaTime _origin;
    private float _gain = 1;
    private float _threshold = 1;
    private (long Index, int Version) _next;

    public ClippingScanner(Scene scene, FontManager fonts, DecoderRegistry decoders)
    {
        _scene = scene;
        SampleRate = scene.GetSampleRate();
        ChannelLayout = scene.GetChannelLayout();
        _composer = new SceneComposer(
            scene, new SceneRenderServices(fonts, decoders), disableResourceShare: true, forceOriginalSource: true)
        {
            SampleRate = SampleRate,
            ChannelLayout = ChannelLayout,
            SoundMixed = OnSoundMixed,
            Mixed = OnMixed,
        };
    }

    public static MediaTime BlockLength { get; } = MediaTime.FromSeconds(1);

    public int SampleRate { get; }

    public AudioChannelLayout ChannelLayout { get; }

    // Moves with every edit that can change the sound.
    public int Version => _composer.Compositor.PlaybackVersion;

    public bool HasExpressions => _composer.Compositor.HasAudioExpressions;

    // Measures the block of the scene from origin, which is where it starts, to end. What is over 0 dB by no more than thresholdDb is
    // left out.
    public ClippingBlock Measure(MediaTime origin, long index, MediaTime end, double thresholdDb)
    {
        MediaTime start = origin + new MediaTime(BlockLength.Flicks * index);
        MediaTime blockEnd = start + BlockLength;
        var range = TimeRange.FromRange(start, blockEnd < end ? blockEnd : end);
        // Where the composer begins anew, what it has read ahead belongs to what was there before.
        if (_next != (index, Version)) _begun.Clear();
        _next = (index + 1, Version);
        _origin = origin;
        _gain = _scene.MasterGain;
        _threshold = (float)Math.Pow(10, Math.Max(LeastDb, thresholdDb) / 20);
        try
        {
            _composer.ComposePlayback(range, end)?.Dispose();
        }
        catch
        {
            _begun.Clear();
            throw;
        }

        return _begun.Remove(index, out ClippingBlock? block) ? block : ClippingBlock.Empty;
    }

    // Closes the files, so that they can be replaced while nothing is measured.
    public void ReleaseSources()
    {
        _begun.Clear();
        _composer.ReleaseSources();
    }

    public void Dispose() => _composer.Dispose();

    private void OnSoundMixed(Sound sound, MediaTime start, AudioBuffer buffer)
    {
        MediaTime soundStart = sound.TimeRange.Value.Start;
        Collect(buffer, start, _gain, (at, peak) =>
        {
            Dictionary<Sound, List<ClippingRange>> sounds = BlockAt(at).Sounds;
            if (!sounds.TryGetValue(sound, out List<ClippingRange>? ranges))
                sounds.Add(sound, ranges = []);
            ClippingRange.Append(ranges, Window(at - soundStart, peak));
        });
    }

    private void OnMixed(MediaTime start, AudioBuffer buffer)
        => Collect(buffer, start, _gain, (at, peak) => ClippingRange.Append(BlockAt(at).Mix, Window(at, peak)));

    private ClippingBlock BlockAt(MediaTime time)
    {
        long index = (time - _origin).Flicks / BlockLength.Flicks;
        if (!_begun.TryGetValue(index, out ClippingBlock? block))
            _begun.Add(index, block = new ClippingBlock());
        return block;
    }

    private static ClippingRange Window(MediaTime start, float peak)
        => new(start, start + new MediaTime(BlockLength.Flicks / WindowsPerSecond), peak);

    // Gives found the start and the peak of each window that is over the threshold with gain.
    private void Collect(AudioBuffer buffer, MediaTime start, float gain, Action<MediaTime, float> found)
    {
        float limit = _threshold / gain;
        float highest = 0;
        for (int channel = 0; channel < buffer.ChannelCount; channel++)
            highest = Math.Max(highest, AudioMath.FindPeak(buffer.GetChannelData(channel)));
        if (!(highest > limit)) return;

        int window = Math.Max(1, buffer.SampleRate / WindowsPerSecond);
        for (int from = 0; from < buffer.SampleCount; from += window)
        {
            int count = Math.Min(window, buffer.SampleCount - from);
            float peak = 0;
            for (int channel = 0; channel < buffer.ChannelCount; channel++)
                peak = Math.Max(peak, AudioMath.FindPeak(buffer.GetChannelData(channel).Slice(from, count)));
            if (peak > limit)
                found(start + MediaTime.FromSamples(from, buffer.SampleRate), peak * gain);
        }
    }
}
