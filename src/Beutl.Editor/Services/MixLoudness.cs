using System.Reactive.Subjects;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Threading;

namespace Beutl.Editor.Services;

// How loud an export is to be, and what no peak of it goes above.
internal readonly record struct LoudnessTarget(double Lufs, double PeakLimitDb = LoudnessTarget.DefaultPeakLimitDb)
{
    public const double DefaultPeakLimitDb = -1;
    public const double LeastLufs = -40;
    public const double MostLufs = -5;
    public const double LeastPeakLimitDb = -9;

    public static bool IsLoudness(double lufs) => lufs is >= LeastLufs and <= MostLufs;

    public static bool IsPeakLimit(double dbtp) => dbtp is >= LeastPeakLimitDb and <= 0;
}

// What gets a mix there: the gain, and how far that takes its highest peak above the limit, where the limiter holds it back. Lufs is
// the loudness that comes of it, which is not the target where the gain would be absurd.
internal readonly record struct LoudnessPlan(double GainDb, double PeakLimitDb, double Lufs, double LimitedDb);

// How loud the mix of a scene is, as MixLoudnessMeter has measured it.
internal sealed class MixLoudness(double? lufs, double? unlimited, double peakDb, double leastDriveDb, double driveStepDb, IReadOnlyList<double?> driven)
{
    // More would only bring up the noise of something that is hardly there.
    private const double MostGainDb = 30;
    private const double LeastGainDb = -60;

    // As it is exported without a target, or null where nothing is heard.
    public double? Lufs => lufs;

    // The true peak of the mix, which can be above 0.
    public double PeakDb => peakDb;

    public LoudnessPlan? Plan(LoudnessTarget target)
    {
        if (lufs is null || GetPlain() is not { } plain) return null;

        double low = LeastGainDb, high = MostGainDb;
        for (int i = 0; i < 40; i++)
        {
            double middle = (low + high) / 2;
            if (At(middle) < target.Lufs) low = middle;
            else high = middle;
        }

        return new LoudnessPlan(high, target.PeakLimitDb, At(high), Math.Max(0, peakDb + high - target.PeakLimitDb));

        double At(double gain) => plain + gain - LostAt(plain, gain - target.PeakLimitDb);
    }

    // The loudness of the mix with all of its peaks. It is taken from the highest drive that held nothing back, where a quiet mix is
    // loud enough for the gate. A mix that is so far above full scale that all of them did is loud enough by itself.
    private double? GetPlain()
    {
        int index = Math.Min((int)Math.Floor((-peakDb - leastDriveDb) / driveStepDb), driven.Count - 1);
        return index < 0 ? unlimited : driven[index] - DriveAt(index);
    }

    private double DriveAt(int index) => leastDriveDb + (index * driveStepDb);

    // How much loudness the limiter takes when the mix is driven into a limit of 0 dB. The measured drives are few, and what lies
    // between them is close to a line. Nothing is lost until the highest peak gets there.
    private double LostAt(double plain, double drive)
    {
        double before = -peakDb, lostBefore = 0;
        if (drive <= before) return 0;

        for (int i = 0; i < driven.Count; i++)
        {
            double at = DriveAt(i);
            if (at <= before) continue;

            double lost = Math.Max(lostBefore, plain + at - (driven[i] ?? plain + at));
            if (drive <= at) return lostBefore + ((lost - lostBefore) * (drive - before) / (at - before));
            (before, lostBefore) = (at, lost);
        }

        // It gets no louder than it was measured to get.
        return lostBefore + (drive - before);
    }
}

// Measures a mix without its master limiter in one pass: how loud it is as it would be exported, its true peak, and how loud it gets
// when a limiter holds back what a gain brings above full scale, for a few gains. MixLoudness works out any other target from these.
internal sealed class MixLoudnessMeter
{
    private const int BlockSize = 8;
    private const double LeastDriveDb = -9;
    private const double DriveStepDb = 3;
    private const int DriveCount = 14;

    private readonly AudioChannelLayout _layout;
    private readonly int _sampleRate;
    private readonly KWeightedEnergy _energy;
    private readonly LoudnessBlocks _unlimited;
    private readonly KWeightedEnergy _exportedEnergy;
    private readonly LoudnessBlocks _exported;
    private readonly MixPeaks _peaks;
    private readonly Drive[] _drives;
    // The energies of the blocks that the limiters look ahead of.
    private readonly double[] _pending;
    private long _blocks;
    private double _blockEnergy;
    private float _blockPeak;
    private int _blockSamples;
    private float _peak;

    public MixLoudnessMeter(int sampleRate, AudioChannelLayout layout)
    {
        (_sampleRate, _layout) = (sampleRate, layout);
        _energy = new KWeightedEnergy(sampleRate, layout);
        _unlimited = new LoudnessBlocks(sampleRate);
        _exportedEnergy = new KWeightedEnergy(sampleRate, layout);
        _exported = new LoudnessBlocks(sampleRate);
        _peaks = new MixPeaks(layout.ChannelCount);
        _drives =
        [
            .. Enumerable.Range(0, DriveCount).Select(i => new Drive(
                (float)Math.Pow(10, (LeastDriveDb + (i * DriveStepDb)) / 20),
                new LimiterGain((double)sampleRate / BlockSize, reach: 1),
                new LoudnessBlocks(sampleRate))),
        ];
        _pending = new double[_drives[0].Limiter.Delay + 1];
    }

    public void Append(AudioBuffer mix, int count)
    {
        ReadOnlySpan<double> energy = _energy.Measure(mix, count);
        _unlimited.Append(energy);
        ReadOnlySpan<float> peaks = _peaks.Measure(mix, count);
        for (int i = 0; i < count; i++)
        {
            _blockEnergy += energy[i];
            if (peaks[i] > _blockPeak) _blockPeak = peaks[i];
            if (++_blockSamples == BlockSize) FinishBlock();
        }

        using var exported = new AudioBuffer(_sampleRate, _layout.ChannelCount, count);
        for (int channel = 0; channel < _layout.ChannelCount; channel++)
        {
            Span<float> samples = exported.GetChannelData(channel);
            mix.GetChannelData(channel)[..count].CopyTo(samples);
            AudioMath.ApplyMasterStage(samples, 1, clampToFullScale: true);
        }

        _exported.Append(_exportedEnergy.Measure(exported, count));
    }

    public MixLoudness Finish()
    {
        // The limiters still hold the last blocks.
        for (int i = 0; i < _pending.Length; i++) FinishBlock();
        return new MixLoudness(
            _exported.Integrate(), _unlimited.Integrate(), 20 * Math.Log10(Math.Max(_peak, 1e-6f)), LeastDriveDb, DriveStepDb,
            [.. _drives.Select(drive => drive.Loudness.Integrate())]);
    }

    private void FinishBlock()
    {
        int length = _pending.Length;
        _pending[_blocks % length] = _blockEnergy;
        // The oldest one, which the gains of now are for.
        double energy = _pending[(_blocks + 1) % length];
        foreach (Drive drive in _drives)
        {
            float gain = drive.Factor * drive.Limiter.Next(_blockPeak * drive.Factor);
            if (_blocks >= length - 1) drive.Loudness.Append(energy * gain * gain, BlockSize);
        }

        if (_blockPeak > _peak) _peak = _blockPeak;
        _blocks++;
        (_blockEnergy, _blockPeak, _blockSamples) = (0, 0, 0);
    }

    private sealed record Drive(float Factor, LimiterGain Limiter, LoudnessBlocks Loudness);
}

internal static class MixLoudnessAnalyzer
{
    // Measures what an export of range, which ExportRange gave, mixes for layout. Called on the thread that edits the scene, or for a
    // scene that nobody edits. A low priority leaves the compose thread to what is played.
    public static async Task<MixLoudness> MeasureAsync(
        Scene scene, FontManager fonts, DecoderRegistry decoders, TimeRange range, int sampleRate, AudioChannelLayout layout,
        IProgress<double>? progress, CancellationToken cancellationToken, DispatchPriority priority = DispatchPriority.Medium)
    {
        using SceneComposer composer = ExportRendererFactory.CreateMixComposer(scene, fonts, decoders, sampleRate);
        return await Task.Run(async () =>
        {
            using var read = new Subject<MediaTime>();
            using var mix = new SampleProviderImpl(scene, composer, sampleRate, read, layout, range, limiter: null, priority);
            var meter = new MixLoudnessMeter(sampleRate, layout);
            for (long position = 0; position < mix.SampleCount; position += sampleRate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using AudioBuffer samples = await mix.ReadNextSamples(sampleRate).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The mix ended early.");
                meter.Append(samples, (int)Math.Min(sampleRate, mix.SampleCount - position));
                progress?.Report(Math.Min(1, (double)(position + sampleRate) / mix.SampleCount));
            }

            return meter.Finish();
        }, cancellationToken);
    }
}
