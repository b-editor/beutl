namespace Beutl.Speech.VoiceIsolation;

// The transform of a real signal whose length is twice a product of 2, 3, 4 and 5, such as the 960 samples that models for 48 kHz take.
internal sealed class RealFft
{
    private const int MaxRadix = 5;
    private readonly int _half;
    private readonly int[] _factors;
    private readonly Complex32[] _twiddles;
    private readonly Complex32[] _split;
    private Complex32[] _data;
    private Complex32[] _work;

    public RealFft(int length)
    {
        if (length < 2 || length % 2 != 0)
            throw new ArgumentOutOfRangeException(nameof(length));
        _half = length / 2;
        _factors = Factor(_half);
        _twiddles = CreateRoots(_half, _half);
        _split = CreateRoots(length, _half + 1);
        _data = new Complex32[_half];
        _work = new Complex32[_half];
    }

    public int Length => _half * 2;

    // spectrum has Length / 2 + 1 values, each as its real and its imaginary part.
    public void Forward(ReadOnlySpan<float> signal, Span<float> spectrum)
    {
        for (int i = 0; i < _half; i++)
            _data[i] = new Complex32(signal[2 * i], signal[2 * i + 1]);
        Transform();
        for (int k = 0; k <= _half; k++)
        {
            Complex32 a = _data[k % _half];
            Complex32 b = _data[(_half - k) % _half].Conjugate();
            Complex32 even = (a + b) * 0.5f;
            Complex32 odd = (a - b) * 0.5f;
            // odd / i
            Complex32 value = even + new Complex32(odd.Imaginary, -odd.Real) * _split[k];
            spectrum[2 * k] = value.Real;
            spectrum[2 * k + 1] = value.Imaginary;
        }
    }

    // The exact opposite of Forward.
    public void Inverse(ReadOnlySpan<float> spectrum, Span<float> signal)
    {
        for (int k = 0; k < _half; k++)
        {
            // What a real signal cannot have at the two ends is left out.
            var a = new Complex32(spectrum[2 * k], k == 0 ? 0 : spectrum[2 * k + 1]);
            int mirror = _half - k;
            var b = new Complex32(spectrum[2 * mirror], mirror == _half ? 0 : -spectrum[2 * mirror + 1]);
            Complex32 even = (a + b) * 0.5f;
            Complex32 odd = (a - b) * 0.5f * _split[k].Conjugate();
            // The transform below is a forward one: conjugated before and after, it goes back.
            _data[k] = (even + new Complex32(-odd.Imaginary, odd.Real)).Conjugate();
        }

        Transform();
        float scale = 1f / _half;
        for (int i = 0; i < _half; i++)
        {
            signal[2 * i] = _data[i].Real * scale;
            signal[2 * i + 1] = -_data[i].Imaginary * scale;
        }
    }

    // Stockham's order, which needs no reordering at the end.
    private void Transform()
    {
        int length = _half;
        int stride = 1;
        Span<Complex32> roots = stackalloc Complex32[MaxRadix * MaxRadix];
        foreach (int radix in _factors)
        {
            int part = length / radix;
            for (int q = 0; q < part; q++)
            {
                // What the inputs of an output are turned by, which is the same all along the stride.
                for (int j = 0; j < radix; j++)
                {
                    for (int r = 0; r < radix; r++)
                        roots[j * MaxRadix + r] = _twiddles[(r * j % radix * (_half / radix) + q * j * stride) % _half];
                }

                for (int j = 0; j < radix; j++)
                {
                    ReadOnlySpan<Complex32> turns = roots.Slice(j * MaxRadix, radix);
                    Span<Complex32> target = _work.AsSpan(stride * (radix * q + j), stride);
                    ReadOnlySpan<Complex32> source = _data.AsSpan(stride * q, stride);
                    for (int k = 0; k < target.Length; k++)
                        target[k] = source[k] * turns[0];
                    for (int r = 1; r < turns.Length; r++)
                    {
                        source = _data.AsSpan(stride * (q + part * r), stride);
                        Complex32 turn = turns[r];
                        for (int k = 0; k < target.Length; k++)
                            target[k] += source[k] * turn;
                    }
                }
            }

            (_data, _work) = (_work, _data);
            length = part;
            stride *= radix;
        }
    }

    private static int[] Factor(int length)
    {
        var factors = new List<int>();
        foreach (int radix in (ReadOnlySpan<int>)[5, 3, 4, 2])
        {
            while (length % radix == 0)
            {
                factors.Add(radix);
                length /= radix;
            }
        }

        return length == 1 ? [.. factors] : throw new ArgumentOutOfRangeException(nameof(length));
    }

    private static Complex32[] CreateRoots(int length, int count)
    {
        var roots = new Complex32[count];
        for (int i = 0; i < count; i++)
        {
            (double sine, double cosine) = Math.SinCos(-2 * Math.PI * i / length);
            roots[i] = new Complex32((float)cosine, (float)sine);
        }

        return roots;
    }

    private readonly record struct Complex32(float Real, float Imaginary)
    {
        public static Complex32 operator +(Complex32 a, Complex32 b) => new(a.Real + b.Real, a.Imaginary + b.Imaginary);

        public static Complex32 operator -(Complex32 a, Complex32 b) => new(a.Real - b.Real, a.Imaginary - b.Imaginary);

        public static Complex32 operator *(Complex32 a, float scale) => new(a.Real * scale, a.Imaginary * scale);

        public static Complex32 operator *(Complex32 a, Complex32 b)
            => new(a.Real * b.Real - a.Imaginary * b.Imaginary, a.Real * b.Imaginary + a.Imaginary * b.Real);

        public Complex32 Conjugate() => new(Real, -Imaginary);
    }
}
