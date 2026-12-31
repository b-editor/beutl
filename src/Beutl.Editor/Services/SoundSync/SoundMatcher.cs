using Beutl.Audio.Graph;

namespace Beutl.Editor.Services.SoundSync;

// Finds where two recordings have the same sound. How they go up and down gives a few places, and the samples themselves tell which of them
// it is, block by block. The limits were measured with recordings of meetings, concerts and choirs: of 2,800 pairs that were off, 70% were
// put right and none was put wrong, and of 12,650 pairs without a common sound none was taken for a match.
internal static class SoundMatcher
{
    private const int Rate = SoundTrack.SampleRate;
    // The samples are compared so far to both sides of a place.
    private const int Reach = 1200;
    private const double BlockSeconds = 4;
    private const double LeastOverlapSeconds = 2;
    // So many blocks, spread over all of the overlap, tell the places apart.
    private const int RankedBlocks = 40;
    private const int BandPlaces = 6;
    private const int LoudnessPlaces = 4;
    // Of the phases, how much counts more than how loud a frequency is.
    private const float Whitening = 0.75f;
    // Beyond that a peak lies on the edge of what was compared, and is none.
    private const double Edge = 0.14;
    // A place counts from so much on, in units of what chance gives, and only when no other one has half of it.
    private const double LeastScore = 10;
    private const double MostOfSecond = 0.5;
    private const double OtherPlaceSeconds = 0.3;
    // A block has the sound where its peak is so many times its noise.
    private const double BlockPeak = 5;
    private const double MatchTolerance = 0.004;
    // Another echo, or a gap in a recording, is not to tilt the line of the clocks.
    private const double ClockTolerance = 0.001;
    private const double MostDrift = 200e-6;

    // What the samples say of a place: the shift there and at which time, how far it stands out, and the line of the clocks.
    private readonly record struct Place(double Shift, double At, double Score, Line Clock, int UsedBlocks);

    // How far the blocks are off the place they were compared at, which is Offset at the time At and changes by Slope in a second.
    private readonly record struct Line(double Offset, double Slope, double At, int Blocks, double SlopeError, double Span);

    // The sound of each block of the first recording in the second one around the place: how much each shift stands out.
    private sealed record Comparison(double[][] Curves, double[] Times, bool[] HasSound, double BlockLength);

    // Null where there is no common sound, or no certain place for it.
    public static SoundMatch? Find(SoundTrack first, SoundTrack second, CancellationToken cancellationToken)
    {
        (double Coarse, Place Place)[] places =
        [
            .. FindPlaces(first, second, cancellationToken)
                .Select(shift => (shift, Refine(first.Samples, second.Samples, shift, RankedBlocks, cancellationToken)))
                .Where(static place => place.Item2 is not null)
                .Select(static place => (place.shift, place.Item2!.Value))
                .Where(static place => Math.Abs(place.Value.Shift - place.shift) <= Edge)
                .OrderByDescending(static place => place.Value.Score),
        ];
        if (places is not [var best, .. var others] || best.Place.Score < LeastScore) return null;

        double runnerUp = others.Where(place => Math.Abs(place.Place.Shift - best.Place.Shift) > OtherPlaceSeconds)
            .Select(static place => place.Place.Score).FirstOrDefault();
        if (runnerUp > MostOfSecond * best.Place.Score) return null;

        if (Refine(first.Samples, second.Samples, best.Coarse, int.MaxValue, cancellationToken) is not { } exact
            || !HoldsWithoutAnyMoment(first.Samples, second.Samples, exact.Shift, cancellationToken))
        {
            return null;
        }

        // Measured with recordings of up to 40 minutes: a drift that these let through is off by 7 ms over all of a recording at most.
        Line clock = exact.Clock;
        return clock is { Blocks: >= 20, Span: >= 240, SlopeError: <= 1e-6 } && clock.Blocks * 2 >= exact.UsedBlocks
            ? new SoundMatch(best.Coarse + clock.Offset, clock.At, clock.Slope)
            : new SoundMatch(exact.Shift, exact.At, null);
    }

    private static IEnumerable<double> FindPlaces(SoundTrack first, SoundTrack second, CancellationToken cancellationToken)
    {
        List<int> places = FindPeaks(Correlate(first.Bands, second.Bands, cancellationToken), BandPlaces);
        foreach (int other in FindPeaks(Correlate([first.Loudness], [second.Loudness], cancellationToken), LoudnessPlaces))
        {
            if (places.TrueForAll(place => Math.Abs(place - other) > 30)) places.Add(other);
        }

        return places.Select(static place => place * (double)SoundTrack.Hop / Rate);
    }

    // How much the curves go alike for each shift in steps of the curves, the first of which is First.
    private static (int First, double[] Values) Correlate(float[][] first, float[][] second, CancellationToken cancellationToken)
    {
        int firstLength = first[0].Length;
        int secondLength = second[0].Length;
        const int LeastOverlap = (int)(LeastOverlapSeconds * Rate / SoundTrack.Hop);
        if (firstLength < LeastOverlap || secondLength < LeastOverlap) return (0, []);

        int size = GetTransformSize(firstLength + secondLength);
        var sumReal = new double[size];
        var sumImaginary = new double[size];
        var firstReal = new double[size];
        var firstImaginary = new double[size];
        var secondReal = new double[size];
        var secondImaginary = new double[size];
        for (int curve = 0; curve < first.Length; curve++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Transform(first[curve], firstReal, firstImaginary);
            Transform(second[curve], secondReal, secondImaginary);
            for (int i = 0; i < size; i++)
            {
                sumReal[i] += (firstReal[i] * secondReal[i]) + (firstImaginary[i] * secondImaginary[i]);
                // The conjugate, so that going forward once more goes back.
                sumImaginary[i] -= (firstImaginary[i] * secondReal[i]) - (firstReal[i] * secondImaginary[i]);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        Fft.Forward<double>(sumReal, sumImaginary);
        double[] firstEnergy = SumEnergy(first);
        double[] secondEnergy = SumEnergy(second);
        double firstMean = (firstEnergy[firstLength] / firstLength) + 1e-9;
        double secondMean = (secondEnergy[secondLength] / secondLength) + 1e-9;
        int from = LeastOverlap - secondLength;
        var values = new double[firstLength - LeastOverlap - from + 1];
        for (int i = 0; i < values.Length; i++)
        {
            int shift = from + i;
            int start = Math.Max(0, shift);
            int end = Math.Min(firstLength, shift + secondLength);
            int length = end - start;
            // A tenth of the mean, so that a silent stretch does not look like a match.
            double one = firstEnergy[end] - firstEnergy[start] + (0.1 * length * firstMean);
            double other = secondEnergy[end - shift] - secondEnergy[start - shift] + (0.1 * length * secondMean);
            values[i] = sumReal[((shift % size) + size) % size] / size / Math.Sqrt(one * other) * Math.Sqrt(length);
        }

        return (from, values);

        static void Transform(float[] curve, double[] real, double[] imaginary)
        {
            Array.Clear(real);
            Array.Clear(imaginary);
            for (int i = 0; i < curve.Length; i++) real[i] = curve[i];
            Fft.Forward<double>(real, imaginary);
        }
    }

    private static double[] SumEnergy(float[][] curves)
    {
        var sums = new double[curves[0].Length + 1];
        for (int i = 0; i < sums.Length - 1; i++)
        {
            double energy = 0;
            foreach (float[] curve in curves) energy += (double)curve[i] * curve[i];
            sums[i + 1] = sums[i] + energy;
        }

        return sums;
    }

    private static List<int> FindPeaks((int First, double[] Values) curve, int count)
    {
        // Half a second.
        const int Apart = Rate / SoundTrack.Hop / 2;
        double[] values = curve.Values;
        var peaks = new List<int>();
        while (peaks.Count < count && values.Length > 0)
        {
            int best = IndexOfMax(values);
            if (double.IsNegativeInfinity(values[best])) break;
            peaks.Add(curve.First + best);
            Array.Fill(values, double.NegativeInfinity, Math.Max(0, best - Apart), Math.Min(values.Length, best + Apart + 1) - Math.Max(0, best - Apart));
        }

        return peaks;
    }

    private static Place? Refine(float[] first, float[] second, double shift, int mostBlocks, CancellationToken cancellationToken)
    {
        if (Compare(first, second, shift, mostBlocks, cancellationToken) is not { } comparison) return null;

        Line line = FitLine(comparison, MatchTolerance);
        double sloped = Score(comparison, line.Offset, line.Slope, line.At);
        double offset = FindCommonOffset(comparison);
        double level = Score(comparison, offset, 0, line.At);
        (double found, double score) = level >= sloped || line.Blocks < 4 ? (offset, level) : (line.Offset, sloped);
        return new Place(shift + found, line.At, score, FitLine(comparison, ClockTolerance), comparison.HasSound.Count(static has => has));
    }

    // Compares the samples of the overlap in blocks, weighing the frequencies more alike than they are.
    private static Comparison? Compare(float[] first, float[] second, double shift, int mostBlocks, CancellationToken cancellationToken)
    {
        int offset = (int)Math.Round(shift * Rate);
        (int start, int end) = FindOverlap(first, second, offset);
        if (end - start < (int)(LeastOverlapSeconds * Rate * 0.75)) return null;

        int count = Math.Max(1, (end - start) / (int)(BlockSeconds * Rate));
        int length = (end - start) / count;
        int[] starts = [.. Enumerable.Range(0, count).Select(i => start + (i * length))];
        if (count > mostBlocks) starts = PickLoudest(starts, mostBlocks, at => Energy(first, at, length) * Energy(second, at - offset, length));

        int size = GetTransformSize(length + (2 * Reach));
        int lowest = (int)Math.Ceiling(SoundTrack.LowestFrequency * size / Rate);
        int highest = (int)(SoundTrack.HighestFrequency * size / Rate);
        var firstReal = new float[size];
        var firstImaginary = new float[size];
        var secondReal = new float[size];
        var secondImaginary = new float[size];
        var real = new float[size];
        var imaginary = new float[size];
        var sorted = new double[(2 * Reach) + 1];
        var curves = new double[starts.Length][];
        var hasSound = new bool[starts.Length];
        for (int block = 0; block < starts.Length; block++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            float firstPeak = Load(first, starts[block], length, firstReal, firstImaginary);
            float secondPeak = Load(second, starts[block] - offset - Reach, length + (2 * Reach), secondReal, secondImaginary);
            Fft.Forward<float>(firstReal, firstImaginary);
            Fft.Forward<float>(secondReal, secondImaginary);
            Array.Clear(real);
            Array.Clear(imaginary);
            for (int i = lowest; i <= highest; i++)
            {
                float re = (firstReal[i] * secondReal[i]) + (firstImaginary[i] * secondImaginary[i]);
                float im = (firstImaginary[i] * secondReal[i]) - (firstReal[i] * secondImaginary[i]);
                float weight = MathF.Pow((re * re) + (im * im), Whitening / 2) + 1e-12f;
                // The conjugate again, of something whose transform is real.
                real[i] = real[size - i] = re / weight;
                imaginary[i] = -im / weight;
                imaginary[size - i] = im / weight;
            }

            Fft.Forward<float>(real, imaginary);
            var curve = new double[(2 * Reach) + 1];
            for (int i = 0; i < curve.Length; i++) curve[i] = real[(size - (2 * Reach) + i) % size] / size;
            hasSound[block] = firstPeak >= 1e-4f && secondPeak >= 1e-4f;
            Standardize(curve, hasSound[block], sorted);
            curves[block] = curve;
        }

        return new Comparison(curves, [.. starts.Select(at => (at + (length / 2.0)) / Rate)], hasSound, length / (double)Rate);

        static double Energy(float[] samples, int start, int length)
        {
            double energy = 0;
            foreach (float sample in samples.AsSpan(start, length)) energy += sample * sample;
            return energy;
        }

        // Returns the peak. What is outside of the recording is silence.
        static float Load(float[] samples, int start, int length, float[] real, float[] imaginary)
        {
            Array.Clear(real);
            Array.Clear(imaginary);
            float peak = 0;
            for (int i = Math.Max(0, -start); i < length && start + i < samples.Length; i++)
            {
                real[i] = samples[start + i];
                peak = Math.Max(peak, Math.Abs(real[i]));
            }

            return peak;
        }
    }

    private static (int Start, int End) FindOverlap(float[] first, float[] second, int offset)
        => (Math.Max(0, offset), Math.Min(first.Length, second.Length + offset));

    // The loudest of each of count stretches.
    private static int[] PickLoudest(int[] starts, int count, Func<int, double> measure)
    {
        var picked = new int[count];
        int from = 0;
        for (int i = 0; i < count; i++)
        {
            int length = (starts.Length / count) + (i < starts.Length % count ? 1 : 0);
            picked[i] = starts.AsSpan(from, length).ToArray().MaxBy(measure);
            from += length;
        }

        return picked;
    }

    // In units of the noise of the curve, which a few high values hardly change.
    private static void Standardize(double[] curve, bool hasSound, double[] sorted)
    {
        if (!hasSound)
        {
            Array.Clear(curve);
            return;
        }

        curve.CopyTo(sorted, 0);
        Array.Sort(sorted);
        double median = sorted[Reach];
        for (int i = 0; i < curve.Length; i++) sorted[i] = Math.Abs(curve[i] - median);
        Array.Sort(sorted);
        double noise = (1.4826 * sorted[Reach]) + 1e-12;
        for (int i = 0; i < curve.Length; i++) curve[i] = (curve[i] - median) / noise;
    }

    // The line that most of the peaks of the blocks lie on.
    private static Line FitLine(Comparison comparison, double tolerance)
    {
        double[] times = comparison.Times;
        int[] peaks = [.. comparison.Curves.Select(IndexOfMax)];
        double[] offsets = [.. comparison.Curves.Select((curve, i) => ToSeconds(FindVertex(curve, peaks[i])))];
        double[] heights = [.. comparison.Curves.Select((curve, i) => curve[peaks[i]])];
        double weights = heights.Sum(static height => Math.Max(height, 1e-3));
        double middle = heights.Select((height, i) => Math.Max(height, 1e-3) * times[i]).Sum() / weights;
        double offset = FindCommonOffset(comparison);
        double slope = 0;
        int[] good = [.. Enumerable.Range(0, times.Length).Where(i => heights[i] > BlockPeak)];
        if (!IsEnough(good)) return new Line(offset, 0, middle, 0, double.PositiveInfinity, 0);

        // Lines through two of them, the same ones each time.
        var random = new Random(1);
        double best = Support(offset, 0);
        for (long left = Math.Min((long)good.Length * (good.Length - 1) / 2, 400); left > 0; left--)
        {
            int one = good[random.Next(good.Length)];
            int other = good[random.Next(good.Length)];
            double apart = times[other] - times[one];
            if (Math.Abs(apart) < 10) continue;
            double tried = (offsets[other] - offsets[one]) / apart;
            if (Math.Abs(tried) > MostDrift) continue;
            double at = offsets[one] - (tried * (times[one] - middle));
            double support = Support(at, tried);
            if (support > best) (best, offset, slope) = (support, at, tried);
        }

        for (int pass = 0; pass < 3; pass++)
        {
            int[] near = FindNear();
            if (!IsEnough(near)) break;
            (offset, slope) = FitLeastSquares(near);
        }

        int[] inliers = FindNear();
        return new Line(offset, slope, middle, inliers.Length, FindSlopeError(inliers), inliers.Length > 0 ? times[inliers[^1]] - times[inliers[0]] : 0);

        bool IsEnough(int[] blocks) => blocks.Length >= 3 && times[blocks[^1]] - times[blocks[0]] > 20;

        double Residual(int block, double at, double by) => offsets[block] - at - (by * (times[block] - middle));

        double Support(double at, double by) => good.Where(i => Math.Abs(Residual(i, at, by)) < tolerance).Sum(i => heights[i]);

        int[] FindNear() => [.. good.Where(i => Math.Abs(Residual(i, offset, slope)) < tolerance)];

        (double, double) FitLeastSquares(int[] blocks)
        {
            double sum = 0, sumTime = 0, sumOffset = 0, sumTimeTime = 0, sumTimeOffset = 0;
            foreach (int i in blocks)
            {
                double weight = heights[i] * heights[i];
                double time = times[i] - middle;
                sum += weight;
                sumTime += weight * time;
                sumOffset += weight * offsets[i];
                sumTimeTime += weight * time * time;
                sumTimeOffset += weight * time * offsets[i];
            }

            double by = ((sum * sumTimeOffset) - (sumTime * sumOffset)) / ((sum * sumTimeTime) - (sumTime * sumTime));
            return ((sumOffset - (by * sumTime)) / sum, by);
        }

        double FindSlopeError(int[] blocks)
        {
            if (blocks.Length < 4) return double.PositiveInfinity;
            double mean = blocks.Average(i => times[i]);
            double errors = blocks.Sum(i => Math.Pow(Residual(i, offset, slope), 2));
            double spread = blocks.Sum(i => Math.Pow(times[i] - mean, 2));
            return Math.Sqrt(errors / (blocks.Length - 2) / Math.Max(spread, 1e-9));
        }
    }

    // Where all blocks together have their peak.
    private static double FindCommonOffset(Comparison comparison)
    {
        var sum = new double[(2 * Reach) + 1];
        foreach (double[] curve in comparison.Curves)
        {
            for (int i = 0; i < sum.Length; i++) sum[i] += curve[i];
        }

        return ToSeconds(FindVertex(sum, IndexOfMax(sum)));
    }

    // How far the blocks together stand out on a line. For sounds that have nothing in common it is the highest of many values with the mean
    // 0 and the deviation 1, however long the recordings are.
    private static double Score(Comparison comparison, double offset, double slope, double at)
    {
        double sum = 0;
        int count = 0;
        for (int block = 0; block < comparison.Curves.Length; block++)
        {
            if (!comparison.HasSound[block]) continue;
            int index = Math.Clamp((int)Math.Round((offset + (slope * (comparison.Times[block] - at))) * Rate) + Reach, 2, (2 * Reach) - 2);
            sum += Max(comparison.Curves[block].AsSpan(index - 2, 5));
            count++;
        }

        return count == 0 ? 0 : sum / Math.Sqrt(count);
    }

    // One knock matches another one. So a match that fewer than three blocks have must hold with any quarter of a second taken out.
    private static bool HoldsWithoutAnyMoment(float[] first, float[] second, double shift, CancellationToken cancellationToken)
    {
        const int Near = Rate / 50;
        const int Moment = Rate / 4;
        const int Fade = Rate / 100;
        if (Compare(first, second, shift, RankedBlocks, cancellationToken) is not { } comparison) return false;

        int[] agreeing =
        [
            .. Enumerable.Range(0, comparison.Curves.Length)
                .Where(i => comparison.HasSound[i] && Max(comparison.Curves[i].AsSpan(Reach - Near, (2 * Near) + 1)) > BlockPeak),
        ];
        if (agreeing.Length >= 3) return true;

        (int start, int end) = FindOverlap(first, second, (int)Math.Round(shift * Rate));
        float[] overlap = first[start..end];
        double there = shift - (start / (double)Rate);
        (int From, int To)[] stretches = overlap.Length > 20 * Rate && agreeing.Length > 0
            ?
            [
                .. agreeing.Select(i => (
                    (int)((comparison.Times[i] - (comparison.BlockLength / 2)) * Rate) - start,
                    (int)((comparison.Times[i] + (comparison.BlockLength / 2)) * Rate) - start)),
            ]
            : [(0, overlap.Length)];
        float[] muted = [.. overlap];
        foreach ((int from, int to) in stretches)
        {
            for (int at = Math.Max(0, from - (Moment / 2)); at < to; at += Moment / 2)
            {
                int left = Math.Max(0, at - Fade);
                int right = Math.Min(overlap.Length, at + Moment + Fade);
                for (int i = left; i < right; i++)
                {
                    int away = i < at ? at - 1 - i : i - Math.Min(overlap.Length, at + Moment);
                    muted[i] = away < 0 ? 0 : overlap[i] * (float)(0.5 - (0.5 * Math.Cos(Math.PI * away / (Fade - 1))));
                }

                bool holds = Refine(muted, second, there, RankedBlocks, cancellationToken) is { } place
                    && Math.Abs(place.Shift - there) <= 0.02 && place.Score >= BlockPeak;
                if (!holds) return false;
                Array.Copy(overlap, left, muted, left, right - left);
            }
        }

        return true;
    }

    private static int GetTransformSize(int length)
    {
        int size = 2;
        while (size < length) size <<= 1;
        return size;
    }

    private static double ToSeconds(double index) => (index - Reach) / Rate;

    private static int IndexOfMax(double[] values)
    {
        int best = 0;
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] > values[best]) best = i;
        }

        return best;
    }

    private static double Max(ReadOnlySpan<double> values)
    {
        double max = double.NegativeInfinity;
        foreach (double value in values) max = Math.Max(max, value);
        return max;
    }

    // Between the samples, on the parabola through the peak and its neighbors.
    private static double FindVertex(double[] values, int peak)
    {
        if (peak <= 0 || peak >= values.Length - 1) return peak;
        double bend = values[peak - 1] - (2 * values[peak]) + values[peak + 1];
        return bend < 0 ? peak + (0.5 * (values[peak - 1] - values[peak + 1]) / bend) : peak;
    }
}
