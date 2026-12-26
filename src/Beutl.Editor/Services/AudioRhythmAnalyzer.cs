using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

internal sealed record AudioRhythmWindow(double StartSeconds, double DurationSeconds);

internal sealed record AudioRhythmFile(
    SoundSource.Resource Resource,
    string FullPath,
    int SampleRate,
    double DurationSeconds
) : IDisposable
{
    public void Dispose() => Resource.Dispose();
}

internal sealed record AudioRhythmAnalysis(
    int SampleRate,
    AudioRhythmWindow AnalyzedWindow,
    double EstimatedBpm,
    double Confidence,
    IReadOnlyList<double> BeatTimesSeconds,
    IReadOnlyList<double> StrongOnsetTimesSeconds
);

// The estimator both the timeline and the agent toolkit use, kept here because the toolkit references the editor.
internal sealed class AudioRhythmAnalyzer(DecoderRegistry? decoders)
{
    private const int WindowSize = 1024;
    private const int HopSize = 512;
    private const double DefaultMinBpm = 60;
    private const double DefaultMaxBpm = 200;
    private const double MinimumPeakNovelty = 0.12;
    private const double PeakThresholdOffset = 0.10;
    private const double PeakRefractorySeconds = 0.18;
    private const double AlignmentToleranceSeconds = 0.08;
    private const int TempoHarmonicCount = 4;
    private const double TempoInitialBlockSeconds = 32;
    private const double TempoReachFractionCap = 0.04;
    private const double HistogramBinWidthBpm = 0.5;
    private const double TempoStepsPerBlock = 16;
    private const int TempoFineSearchHalfWidth = 16;
    private const double TempoFineSearchDivisor = 16;

    private static readonly double[] s_hannWindow = CreateHannWindow();

    // Analyzes decoded PCM samples, as the timeline's BPM estimate and the tests do.
    internal AudioRhythmAnalysis AnalyzePcm(
        ReadOnlySpan<float> monoSamples,
        int sampleRate,
        CancellationToken cancellationToken = default
    )
    {
        return AnalyzePcm(monoSamples, sampleRate, DefaultMinBpm, DefaultMaxBpm, 0, cancellationToken);
    }

    public ValueTask<AudioRhythmAnalysis> AnalyzeFileAsync(
        string path,
        double? startSeconds,
        double? durationSeconds,
        double? expectedBpmMin,
        double? expectedBpmMax,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // Decoding and analysis take as long as the recording is long, so they leave the caller's thread.
        return new ValueTask<AudioRhythmAnalysis>(
            Task.Run(
                () =>
                    AnalyzeFile(path, startSeconds, durationSeconds, expectedBpmMin, expectedBpmMax, cancellationToken),
                cancellationToken
            )
        );
    }

    private AudioRhythmAnalysis AnalyzeFile(
        string path,
        double? startSeconds,
        double? durationSeconds,
        double? expectedBpmMin,
        double? expectedBpmMax,
        CancellationToken cancellationToken
    )
    {
        using AudioRhythmFile file = OpenAudioFile(path);
        SoundSource.Resource resource = file.Resource;

        double normalizedStartSeconds = NormalizeStartSeconds(startSeconds);
        (double minBpm, double maxBpm) = NormalizeBpmRange(expectedBpmMin, expectedBpmMax);
        cancellationToken.ThrowIfCancellationRequested();

        int sampleRate = file.SampleRate;
        double sourceDurationSeconds = file.DurationSeconds;

        double availableDurationSeconds = Math.Max(0, sourceDurationSeconds - normalizedStartSeconds);
        double normalizedDurationSeconds = NormalizeDurationSeconds(durationSeconds, availableDurationSeconds);
        long startSample = checked((long)Math.Round(normalizedStartSeconds * sampleRate));
        long sampleLength = checked((long)Math.Round(normalizedDurationSeconds * sampleRate));
        if (sampleLength > int.MaxValue)
        {
            throw new AudioRhythmException(
                AudioRhythmError.ValidationRejected,
                "The requested analysis window is too long for a single PCM read.",
                path,
                "Pass durationSeconds to analyze a shorter window."
            );
        }

        if (sampleLength <= 0)
        {
            return Empty(sampleRate, normalizedStartSeconds, 0);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!resource.Read((int)Math.Min(startSample, int.MaxValue), (int)sampleLength, out AudioBuffer? audio))
        {
            throw new AudioRhythmException(
                AudioRhythmError.CodecUnavailable,
                $"Audio samples could not be read from '{file.FullPath}'."
            );
        }

        using (audio)
        {
            using var converted = AudioChannelMatrix.ConvertOrNull(
                audio,
                resource.ChannelLayout,
                AudioChannelLayout.Stereo
            );
            AudioBuffer stereo = converted ?? audio;
            // The analysis has always used the left channel only.
            float[] samples = stereo.GetChannelData(0).ToArray();

            cancellationToken.ThrowIfCancellationRequested();
            return AnalyzePcm(samples, audio.SampleRate, minBpm, maxBpm, normalizedStartSeconds, cancellationToken);
        }
    }

    internal AudioRhythmFile OpenAudioFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new AudioRhythmException(
                AudioRhythmError.MediaNotFound,
                $"Media file not found: {fullPath}",
                fullPath
            );
        }

        var source = new SoundSource();
        source.ReadFrom(UriHelper.CreateFromPath(fullPath));
        var resource = (SoundSource.Resource)
            source.ToResource(
                new CompositionContext(MediaTime.Zero) { Decoders = decoders, DisableResourceShare = true }
            );

        try
        {
            if (resource.MediaReader is null || resource.SampleRate <= 0)
            {
                throw new AudioRhythmException(
                    AudioRhythmError.CodecUnavailable,
                    $"No audio decoder could open '{fullPath}'."
                );
            }

            int sampleRate = resource.SampleRate;
            double durationSeconds =
                resource.Duration > MediaTime.Zero
                    ? resource.Duration.ToSeconds()
                    : resource.MediaReader.AudioInfo.NumSamples.ToDouble() / Math.Max(1, sampleRate);
            if (durationSeconds <= 0)
            {
                throw new AudioRhythmException(
                    AudioRhythmError.CodecUnavailable,
                    $"Audio duration could not be read from '{fullPath}'."
                );
            }

            return new AudioRhythmFile(resource, fullPath, sampleRate, durationSeconds);
        }
        catch
        {
            resource.Dispose();
            throw;
        }
    }

    private static AudioRhythmAnalysis AnalyzePcm(
        ReadOnlySpan<float> monoSamples,
        int sampleRate,
        double expectedBpmMin,
        double expectedBpmMax,
        double timeOffsetSeconds,
        CancellationToken cancellationToken
    )
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
        }

        (double minBpm, double maxBpm) = NormalizeBpmRange(expectedBpmMin, expectedBpmMax);
        double durationSeconds = monoSamples.Length / (double)sampleRate;
        if (monoSamples.Length == 0)
        {
            return Empty(sampleRate, timeOffsetSeconds, durationSeconds);
        }

        int frameCount = Math.Max(1, (int)Math.Ceiling(monoSamples.Length / (double)HopSize) + 1);
        double[] energyNovelty = new double[frameCount];
        double[] fluxNovelty = new double[frameCount];
        double[] previousSpectrum = new double[WindowSize / 2];
        double[] real = new double[WindowSize];
        double[] imaginary = new double[WindowSize];

        double previousEnergy = 0;
        for (int frame = 0; frame < frameCount; frame++)
        {
            if (frame % 1024 == 0)
                cancellationToken.ThrowIfCancellationRequested();

            int frameStart = (frame * HopSize) - (WindowSize / 2);
            Array.Clear(imaginary);
            double energy = 0;
            for (int i = 0; i < WindowSize; i++)
            {
                int sampleIndex = frameStart + i;
                double sample = sampleIndex >= 0 && sampleIndex < monoSamples.Length ? monoSamples[sampleIndex] : 0;
                double windowed = sample * s_hannWindow[i];
                real[i] = windowed;
                energy += windowed * windowed;
            }

            energy = Math.Log(1 + (energy / WindowSize));
            energyNovelty[frame] = Math.Max(0, energy - previousEnergy);
            previousEnergy = energy;

            Fft.Forward<double>(real, imaginary);
            double flux = 0;
            for (int bin = 0; bin < previousSpectrum.Length; bin++)
            {
                double magnitude = Math.Sqrt((real[bin] * real[bin]) + (imaginary[bin] * imaginary[bin]));
                flux += Math.Max(0, magnitude - previousSpectrum[bin]);
                previousSpectrum[bin] = magnitude;
            }

            fluxNovelty[frame] = flux / previousSpectrum.Length;
        }

        double[] novelty = CombineNovelty(energyNovelty, fluxNovelty);
        List<OnsetPeak> onsets = PickOnsets(novelty, sampleRate, timeOffsetSeconds);
        if (onsets.Count == 0)
        {
            return Empty(sampleRate, timeOffsetSeconds, durationSeconds);
        }

        double hopSeconds = HopSize / (double)sampleRate;
        RhythmEstimate estimate = EstimateTempo(
            onsets,
            durationSeconds,
            minBpm,
            maxBpm,
            timeOffsetSeconds,
            hopSeconds,
            cancellationToken
        );
        double[] strongOnsets = onsets.Select(onset => RoundSeconds(onset.TimeSeconds)).ToArray();

        return new AudioRhythmAnalysis(
            sampleRate,
            new AudioRhythmWindow(RoundSeconds(timeOffsetSeconds), RoundSeconds(durationSeconds)),
            RoundBpm(estimate.Bpm),
            Math.Round(estimate.Confidence, 3, MidpointRounding.AwayFromZero),
            estimate.BeatTimesSeconds.Select(RoundSeconds).ToArray(),
            strongOnsets
        );
    }

    private static AudioRhythmAnalysis Empty(int sampleRate, double timeOffsetSeconds, double durationSeconds)
    {
        return new AudioRhythmAnalysis(
            sampleRate,
            new AudioRhythmWindow(RoundSeconds(timeOffsetSeconds), RoundSeconds(durationSeconds)),
            0,
            0,
            [],
            []
        );
    }

    private static double[] CombineNovelty(double[] energyNovelty, double[] fluxNovelty)
    {
        double maxEnergy = Math.Max(1e-9, energyNovelty.Max());
        double maxFlux = Math.Max(1e-9, fluxNovelty.Max());
        double[] novelty = new double[energyNovelty.Length];
        for (int i = 0; i < novelty.Length; i++)
        {
            novelty[i] = (energyNovelty[i] / maxEnergy * 0.45) + (fluxNovelty[i] / maxFlux * 0.55);
        }

        if (novelty.Length < 3)
        {
            return novelty;
        }

        double[] smoothed = new double[novelty.Length];
        smoothed[0] = novelty[0];
        smoothed[^1] = novelty[^1];
        for (int i = 1; i < novelty.Length - 1; i++)
        {
            smoothed[i] = (novelty[i - 1] + (novelty[i] * 2) + novelty[i + 1]) / 4d;
        }

        return smoothed;
    }

    private static List<OnsetPeak> PickOnsets(double[] novelty, int sampleRate, double timeOffsetSeconds)
    {
        var peaks = new List<OnsetPeak>();
        int refractoryFrames = Math.Max(1, (int)Math.Round(PeakRefractorySeconds * sampleRate / HopSize));
        int lastPeak = -refractoryFrames;
        for (int i = 0; i < novelty.Length; i++)
        {
            double threshold = LocalThreshold(novelty, i);
            double previous = i == 0 ? double.NegativeInfinity : novelty[i - 1];
            double next = i == novelty.Length - 1 ? double.NegativeInfinity : novelty[i + 1];
            bool localMaximum = novelty[i] >= previous && novelty[i] > next;
            if (
                !localMaximum
                || novelty[i] < threshold
                || novelty[i] < MinimumPeakNovelty
                || i - lastPeak < refractoryFrames
            )
            {
                continue;
            }

            double timeSeconds = timeOffsetSeconds + (i * HopSize / (double)sampleRate);
            peaks.Add(new OnsetPeak(timeSeconds, novelty[i]));
            lastPeak = i;
        }

        return peaks;
    }

    private static double LocalThreshold(double[] novelty, int index)
    {
        int start = Math.Max(0, index - 6);
        int end = Math.Min(novelty.Length - 1, index + 6);
        double sum = 0;
        double sumSq = 0;
        int count = 0;
        for (int i = start; i <= end; i++)
        {
            sum += novelty[i];
            sumSq += novelty[i] * novelty[i];
            count++;
        }

        double mean = sum / count;
        double variance = Math.Max(0, (sumSq / count) - (mean * mean));
        return mean + Math.Sqrt(variance) * 0.35 + PeakThresholdOffset;
    }

    private static RhythmEstimate EstimateTempo(
        IReadOnlyList<OnsetPeak> onsets,
        double windowDurationSeconds,
        double minBpm,
        double maxBpm,
        double timeOffsetSeconds,
        double hopSeconds,
        CancellationToken cancellationToken
    )
    {
        if (onsets.Count < 2)
        {
            return new RhythmEstimate(0, 0, []);
        }

        const int binsPerBpm = 2;
        int minBin = (int)Math.Round(minBpm * binsPerBpm);
        int maxBin = (int)Math.Round(maxBpm * binsPerBpm);
        double[] histogram = new double[maxBin - minBin + 1];
        double totalWeight = 0;
        for (int i = 0; i < onsets.Count; i++)
        {
            for (int j = i + 1; j < onsets.Count; j++)
            {
                double interval = onsets[j].TimeSeconds - onsets[i].TimeSeconds;
                if (interval <= 0)
                {
                    continue;
                }

                for (int subdivision = 1; subdivision <= 4; subdivision++)
                {
                    double beatInterval = interval / subdivision;
                    double bpm = 60d / beatInterval;
                    if (bpm < minBpm || bpm > maxBpm)
                    {
                        continue;
                    }

                    int bin = (int)Math.Round(bpm * binsPerBpm) - minBin;
                    double weight = Math.Sqrt(onsets[i].Strength * onsets[j].Strength) / subdivision;
                    histogram[bin] += weight;
                    totalWeight += weight;
                }
            }
        }

        double bpmEstimate;
        double concentration;
        if (totalWeight <= 0)
        {
            // A range narrowed to one tempo has no histogram weight to choose from, so the constraint supplies it.
            if (minBpm != maxBpm)
            {
                return new RhythmEstimate(0, 0, []);
            }

            bpmEstimate = minBpm;
            concentration = 0;
        }
        else
        {
            int bestBin = 0;
            for (int i = 1; i < histogram.Length; i++)
            {
                if (histogram[i] > histogram[bestBin])
                {
                    bestBin = i;
                }
            }

            bpmEstimate = (bestBin + minBin) / (double)binsPerBpm;
            concentration = histogram[bestBin] / totalWeight;
        }

        double refinedBpm = RefineTempo(onsets, bpmEstimate, minBpm, maxBpm, hopSeconds, cancellationToken);
        double beatIntervalSeconds = 60d / refinedBpm;
        double phase = SelectBeatPhase(
            onsets,
            beatIntervalSeconds,
            timeOffsetSeconds,
            windowDurationSeconds,
            cancellationToken
        );
        phase = RefineBeatPhase(onsets, phase, beatIntervalSeconds);
        double[] beatTimes = BuildBeatGrid(
            phase,
            beatIntervalSeconds,
            timeOffsetSeconds,
            windowDurationSeconds,
            hopSeconds
        );
        double alignment = BeatAlignmentScore(onsets, beatTimes);
        double confidence = Math.Clamp(
            (0.45 * Math.Min(1, onsets.Count / 8d)) + (0.35 * concentration) + (0.20 * alignment),
            0,
            1
        );
        return new RhythmEstimate(refinedBpm, confidence, beatTimes);
    }

    // Histogram bins are too coarse for a grid that spans minutes, so the tempo is refined against the onsets.
    private static double RefineTempo(
        IReadOnlyList<OnsetPeak> onsets,
        double bpm,
        double minBpm,
        double maxBpm,
        double hopSeconds,
        CancellationToken cancellationToken
    )
    {
        double firstTimeSeconds = onsets[0].TimeSeconds;
        double span = onsets[^1].TimeSeconds - firstTimeSeconds;
        if (span <= 0)
        {
            return bpm;
        }

        double minFrequency = minBpm / 60d;
        double maxFrequency = maxBpm / 60d;
        double center = Math.Clamp(bpm / 60d, minFrequency, maxFrequency);
        double reach =
            (center * Math.Min(TempoReachFractionCap, hopSeconds * center)) + (HistogramBinWidthBpm / 2d / 60d);

        double[] times = new double[onsets.Count];
        double[] strengths = new double[onsets.Count];
        for (int i = 0; i < onsets.Count; i++)
        {
            times[i] = onsets[i].TimeSeconds - firstTimeSeconds;
            strengths[i] = onsets[i].Strength;
        }

        double blockSeconds = Math.Min(span, TempoInitialBlockSeconds);
        int maxBlockCount = Math.Max(1, (int)Math.Ceiling(span / blockSeconds));
        double[] blockReal = new double[maxBlockCount];
        double[] blockImag = new double[maxBlockCount];

        // Short blocks keep each block's peak wide enough for a coarse first search, and the block length grows
        // until the whole recording narrows the peak to the precision the grid needs.
        double step = 0;
        while (true)
        {
            step = 1d / (TempoStepsPerBlock * blockSeconds);
            int candidateCount = (int)Math.Ceiling(reach / step);
            center = FindBestTempoFrequency(
                times,
                strengths,
                center,
                step,
                candidateCount,
                blockSeconds,
                minFrequency,
                maxFrequency,
                blockReal,
                blockImag,
                cancellationToken
            );
            if (blockSeconds >= span)
            {
                break;
            }

            reach = 2d * step;
            blockSeconds = Math.Min(blockSeconds * 2d, span);
        }

        center = FindBestTempoFrequency(
            times,
            strengths,
            center,
            step / TempoFineSearchDivisor,
            TempoFineSearchHalfWidth,
            blockSeconds,
            minFrequency,
            maxFrequency,
            blockReal,
            blockImag,
            cancellationToken
        );
        return 60d * center;
    }

    private static double FindBestTempoFrequency(
        double[] times,
        double[] strengths,
        double center,
        double step,
        int halfCount,
        double blockSeconds,
        double minFrequency,
        double maxFrequency,
        double[] blockReal,
        double[] blockImag,
        CancellationToken cancellationToken
    )
    {
        double bestFrequency = Math.Clamp(center, minFrequency, maxFrequency);
        double bestScore = double.NegativeInfinity;
        for (int k = -halfCount; k <= halfCount; k++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double frequency = Math.Clamp(center + (k * step), minFrequency, maxFrequency);
            double score = ScoreTempo(times, strengths, frequency, blockSeconds, blockReal, blockImag);
            if (score > bestScore)
            {
                bestScore = score;
                bestFrequency = frequency;
            }
        }

        return bestFrequency;
    }

    private static double ScoreTempo(
        double[] times,
        double[] strengths,
        double frequency,
        double blockSeconds,
        double[] blockReal,
        double[] blockImag
    )
    {
        int blockCount = Math.Max(1, (int)Math.Ceiling(times[^1] / blockSeconds));
        double total = 0;
        for (int harmonic = 1; harmonic <= TempoHarmonicCount; harmonic++)
        {
            Array.Clear(blockReal, 0, blockCount);
            Array.Clear(blockImag, 0, blockCount);
            double angularFrequency = 2d * Math.PI * harmonic * frequency;
            for (int i = 0; i < times.Length; i++)
            {
                double time = times[i];
                int block = Math.Min((int)Math.Floor(time / blockSeconds), blockCount - 1);
                double angle = angularFrequency * time;
                double strength = strengths[i];
                blockReal[block] += strength * Math.Cos(angle);
                blockImag[block] += strength * Math.Sin(angle);
            }

            for (int block = 0; block < blockCount; block++)
            {
                total += Math.Sqrt((blockReal[block] * blockReal[block]) + (blockImag[block] * blockImag[block]));
            }
        }

        return total;
    }

    private static double SelectBeatPhase(
        IReadOnlyList<OnsetPeak> onsets,
        double beatIntervalSeconds,
        double timeOffsetSeconds,
        double windowDurationSeconds,
        CancellationToken cancellationToken
    )
    {
        // The onsets come in time order, so each beat finds its nearest one by binary search.
        double[] onsetTimes = [.. onsets.Select(onset => onset.TimeSeconds)];
        double bestPhase = onsets[0].TimeSeconds;
        double bestScore = double.NegativeInfinity;
        foreach (OnsetPeak onset in onsets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double score = ScoreBeatPhase(
                onsetTimes,
                onset.TimeSeconds,
                beatIntervalSeconds,
                timeOffsetSeconds,
                windowDurationSeconds
            );
            if (score > bestScore)
            {
                bestScore = score;
                bestPhase = onset.TimeSeconds;
            }
        }

        return bestPhase;
    }

    private static double RefineBeatPhase(IReadOnlyList<OnsetPeak> onsets, double phase, double beatIntervalSeconds)
    {
        double tolerance = Math.Min(AlignmentToleranceSeconds, beatIntervalSeconds / 8d);
        double residualSum = 0;
        double weightSum = 0;
        foreach (OnsetPeak onset in onsets)
        {
            double residual = Math.IEEERemainder(onset.TimeSeconds - phase, beatIntervalSeconds);
            if (Math.Abs(residual) > tolerance)
            {
                continue;
            }

            residualSum += residual * onset.Strength;
            weightSum += onset.Strength;
        }

        return weightSum > 0 ? phase + (residualSum / weightSum) : phase;
    }

    private static double ScoreBeatPhase(
        double[] onsetTimes,
        double phase,
        double beatIntervalSeconds,
        double timeOffsetSeconds,
        double windowDurationSeconds
    )
    {
        double score = 0;
        double windowEnd = timeOffsetSeconds + windowDurationSeconds;
        double first = phase;
        while (first - beatIntervalSeconds >= timeOffsetSeconds)
        {
            first -= beatIntervalSeconds;
        }

        for (double beat = first; beat <= windowEnd + 1e-6; beat += beatIntervalSeconds)
        {
            double nearest = NearestDistance(onsetTimes, beat);
            if (nearest <= AlignmentToleranceSeconds)
            {
                score += 1 - (nearest / AlignmentToleranceSeconds);
            }
        }

        return score;
    }

    private static double NearestDistance(double[] sortedTimes, double time)
    {
        int index = Array.BinarySearch(sortedTimes, time);
        if (index >= 0)
            return 0;

        index = ~index;
        double nearest = index < sortedTimes.Length ? sortedTimes[index] - time : double.PositiveInfinity;
        return index > 0 ? Math.Min(nearest, time - sortedTimes[index - 1]) : nearest;
    }

    private static double[] BuildBeatGrid(
        double phase,
        double beatIntervalSeconds,
        double timeOffsetSeconds,
        double windowDurationSeconds,
        double hopSeconds
    )
    {
        var beats = new List<double>();
        double windowEnd = timeOffsetSeconds + windowDurationSeconds;
        // Onsets are measured to half a hop, so a beat this little before the window is the one at its start.
        double earliest = timeOffsetSeconds - (hopSeconds / 2d) - 1e-6;
        double current = phase;
        while (current - beatIntervalSeconds >= earliest)
        {
            current -= beatIntervalSeconds;
        }

        while (current <= windowEnd + 1e-6)
        {
            if (current >= earliest)
            {
                beats.Add(Math.Max(current, timeOffsetSeconds));
            }

            current += beatIntervalSeconds;
        }

        return beats.ToArray();
    }

    // beats is BuildBeatGrid's result, in time order.
    private static double BeatAlignmentScore(IReadOnlyList<OnsetPeak> onsets, double[] beats)
    {
        if (beats.Length == 0 || onsets.Count == 0)
        {
            return 0;
        }

        int aligned = 0;
        foreach (OnsetPeak onset in onsets)
        {
            double nearest = NearestDistance(beats, onset.TimeSeconds);
            if (nearest <= AlignmentToleranceSeconds)
            {
                aligned++;
            }
        }

        return aligned / (double)onsets.Count;
    }

    private static double[] CreateHannWindow()
    {
        double[] window = new double[WindowSize];
        for (int i = 0; i < window.Length; i++)
        {
            window[i] = 0.5 - (0.5 * Math.Cos(2d * Math.PI * i / (WindowSize - 1)));
        }

        return window;
    }

    private static double NormalizeStartSeconds(double? seconds)
    {
        if (seconds is null)
        {
            return 0;
        }

        if (!double.IsFinite(seconds.Value) || seconds.Value < 0)
        {
            throw new AudioRhythmException(
                AudioRhythmError.ValidationRejected,
                "startSeconds must be a finite non-negative number.",
                seconds.Value.ToString("R")
            );
        }

        return seconds.Value;
    }

    private static double NormalizeDurationSeconds(double? seconds, double availableDurationSeconds)
    {
        if (seconds is null)
        {
            return availableDurationSeconds;
        }

        if (!double.IsFinite(seconds.Value) || seconds.Value <= 0)
        {
            throw new AudioRhythmException(
                AudioRhythmError.ValidationRejected,
                "durationSeconds must be a finite positive number.",
                seconds.Value.ToString("R")
            );
        }

        return Math.Min(seconds.Value, availableDurationSeconds);
    }

    private static (double Min, double Max) NormalizeBpmRange(double? min, double? max)
    {
        double normalizedMin = min ?? DefaultMinBpm;
        double normalizedMax = max ?? DefaultMaxBpm;
        if (!double.IsFinite(normalizedMin) || !double.IsFinite(normalizedMax))
        {
            throw new AudioRhythmException(
                AudioRhythmError.ValidationRejected,
                "expectedBpmMin and expectedBpmMax must be finite numbers."
            );
        }

        normalizedMin = Math.Max(DefaultMinBpm, normalizedMin);
        normalizedMax = Math.Min(DefaultMaxBpm, normalizedMax);
        if (normalizedMin > normalizedMax)
        {
            throw new AudioRhythmException(
                AudioRhythmError.ValidationRejected,
                "The BPM constraint must overlap the supported 60-200 BPM range."
            );
        }

        return (normalizedMin, normalizedMax);
    }

    private static double RoundSeconds(double seconds) => Math.Round(seconds, 4, MidpointRounding.AwayFromZero);

    private static double RoundBpm(double bpm) => Math.Round(bpm, 2, MidpointRounding.AwayFromZero);

    private readonly record struct OnsetPeak(double TimeSeconds, double Strength);

    private sealed record RhythmEstimate(double Bpm, double Confidence, IReadOnlyList<double> BeatTimesSeconds);
}
