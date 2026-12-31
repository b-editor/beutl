namespace Beutl.Editor.Services;

// The K-weighted energy of a signal in hops of 100 ms, which the blocks that BS.1770 gates are made of.
internal sealed class LoudnessBlocks(int sampleRate)
{
    private const double AbsoluteGateLufs = -70;
    private const int HopsPerSecond = 10;
    private const int MomentaryHops = 4;

    private readonly List<(double Energy, int Samples)> _hops = [];
    private double _hopEnergy;
    private int _hopSamples;

    // Rates that 100 ms does not divide evenly spread the remainder over the hops.
    private int HopSize
    {
        get
        {
            long hop = _hops.Count;
            return (int)(((hop + 1) * sampleRate / HopsPerSecond) - (hop * sampleRate / HopsPerSecond));
        }
    }

    public void Append(ReadOnlySpan<double> energy)
    {
        while (!energy.IsEmpty)
        {
            int length = Math.Min(energy.Length, HopSize - _hopSamples);
            double sum = 0;
            foreach (double value in energy[..length])
            {
                sum += value;
            }

            Append(sum, length);
            energy = energy[length..];
        }
    }

    // Takes a few samples at once, whose energy is energy. They all count to the hop that they begin in.
    public void Append(double energy, int samples)
    {
        _hopEnergy += energy;
        _hopSamples += samples;
        if (_hopSamples < HopSize) return;

        _hops.Add((_hopEnergy, _hopSamples));
        _hopEnergy = 0;
        _hopSamples = 0;
    }

    // The mean energy of each full block, one starting at every 100 ms hop.
    public double[] Measure(int hopsPerBlock)
    {
        var blocks = new double[Math.Max(0, _hops.Count - hopsPerBlock + 1)];
        for (int start = 0; start < blocks.Length; start++)
        {
            double energy = 0;
            long samples = 0;
            for (int i = start; i < start + hopsPerBlock; i++)
            {
                energy += _hops[i].Energy;
                samples += _hops[i].Samples;
            }

            blocks[start] = energy / samples;
        }

        return blocks;
    }

    // The integrated loudness, or null where nothing is loud enough to count.
    public double? Integrate() => Integrate(Measure(MomentaryHops));

    public static double? Integrate(double[] momentary)
    {
        double[] gated = Gate(momentary, relativeGateLu: -10);
        return gated.Length > 0 ? ToLufs(gated.Average()) : null;
    }

    // The blocks above the absolute gate that also pass a gate relative to the mean of those.
    public static double[] Gate(double[] blocks, double relativeGateLu)
    {
        double[] audible = [.. blocks.Where(block => ToLufs(block) > AbsoluteGateLufs)];
        if (audible.Length == 0)
            return [];

        double threshold = audible.Average() * Math.Pow(10, relativeGateLu / 10);
        return [.. audible.Where(block => block > threshold)];
    }

    public static double ToLufs(double energy) => -0.691 + (10 * Math.Log10(energy));
}
