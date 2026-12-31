using System.Numerics;

namespace Beutl.Editor.Services.SoundSync;

// Brings a stream of samples to the rate of a SoundTrack, with a windowed sinc that keeps out what is above half of it. A sample of the
// result is at exactly the same time as in the file.
internal sealed class SoundTrackResampler
{
    private const int ZeroCrossings = 16;
    private const double Passband = 0.95;

    // One sample of the result takes _step / _phases samples of the input.
    private readonly int _step;
    private readonly int _phases;
    private readonly int _reach;
    private readonly float[][] _kernels;
    private readonly List<float> _result;
    private float[] _input;
    private int _length;
    // Where _input starts in the file, without what stands before it.
    private long _start;

    public SoundTrackResampler(int sampleRate, int expectedLength = 0)
    {
        int divisor = (int)BigInteger.GreatestCommonDivisor(sampleRate, SoundTrack.SampleRate);
        _step = sampleRate / divisor;
        _phases = SoundTrack.SampleRate / divisor;
        double cutoff = Math.Min(1, SoundTrack.SampleRate / (double)sampleRate) * Passband;
        double reach = ZeroCrossings / cutoff;
        _reach = (int)Math.Ceiling(reach) + 1;
        _kernels = [.. Enumerable.Range(0, _phases).Select(phase => CreateKernel(phase / (double)_phases, cutoff, reach))];
        _result = new List<float>(expectedLength);
        // Silence before the file, so that its first samples have something on both sides.
        _input = new float[sampleRate + (4 * _reach)];
        _length = _reach;
        _start = -_reach;
    }

    public void Append(ReadOnlySpan<float> samples)
    {
        if (_length + samples.Length > _input.Length) Array.Resize(ref _input, Math.Max(_input.Length * 2, _length + samples.Length));
        samples.CopyTo(_input.AsSpan(_length));
        _length += samples.Length;
        Run();
    }

    public float[] Finish()
    {
        long end = (_start + _length) * _phases / _step;
        Append(new float[(2 * _reach) + 1]);
        return [.. _result.Take((int)Math.Min(end, _result.Count))];
    }

    private void Run()
    {
        int size = (2 * _reach) + 1;
        while (true)
        {
            long position = (long)_result.Count * _step;
            long first = (position / _phases) - _reach - _start;
            if (first + size > _length) break;
            _result.Add(Dot(_kernels[position % _phases], _input.AsSpan((int)first, size)));
        }

        int used = (int)Math.Clamp(((long)_result.Count * _step / _phases) - _reach - _start, 0, _length);
        _input.AsSpan(used, _length - used).CopyTo(_input);
        _length -= used;
        _start += used;
    }

    private float[] CreateKernel(double phase, double cutoff, double reach)
    {
        var kernel = new float[(2 * _reach) + 1];
        for (int i = 0; i < kernel.Length; i++)
        {
            double distance = i - _reach - phase;
            if (Math.Abs(distance) >= reach) continue;
            double angle = Math.PI * distance * cutoff;
            double sinc = Math.Abs(angle) < 1e-9 ? 1 : Math.Sin(angle) / angle;
            kernel[i] = (float)(sinc * (0.5 + (0.5 * Math.Cos(Math.PI * distance / reach))) * cutoff);
        }

        return kernel;
    }

    private static float Dot(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        var sum = Vector<float>.Zero;
        int i = 0;
        for (; i <= left.Length - Vector<float>.Count; i += Vector<float>.Count)
            sum += new Vector<float>(left[i..]) * new Vector<float>(right[i..]);
        float result = Vector.Sum(sum);
        for (; i < left.Length; i++) result += left[i] * right[i];
        return result;
    }
}
