namespace Beutl.Editor.Services;

// Direct-form II transposed biquad. Used for the K-weighting filters that
// BS.1770 specifies for loudness measurement. Coefficients and state are kept
// in double precision so low-frequency high-pass poles stay accurate at all
// sample rates.
internal sealed class Biquad
{
    public double B0 { get; private set; } = 1.0;
    public double B1 { get; private set; }
    public double B2 { get; private set; }
    public double A1 { get; private set; }
    public double A2 { get; private set; }

    private double _z1;
    private double _z2;

    public void SetCoefficients(double b0, double b1, double b2, double a1, double a2)
    {
        B0 = b0;
        B1 = b1;
        B2 = b2;
        A1 = a1;
        A2 = a2;
    }

    public void Reset()
    {
        _z1 = 0.0;
        _z2 = 0.0;
    }

    public void Process(ReadOnlySpan<float> input, Span<float> output)
    {
        double b0 = B0,
            b1 = B1,
            b2 = B2,
            a1 = A1,
            a2 = A2;
        double z1 = _z1,
            z2 = _z2;
        for (int i = 0; i < input.Length; i++)
        {
            double x = input[i];
            double y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            output[i] = (float)y;
        }
        _z1 = z1;
        _z2 = z2;
    }

    public void Process(ReadOnlySpan<double> input, Span<double> output)
    {
        double b0 = B0,
            b1 = B1,
            b2 = B2,
            a1 = A1,
            a2 = A2;
        double z1 = _z1,
            z2 = _z2;
        for (int i = 0; i < input.Length; i++)
        {
            double x = input[i];
            double y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            output[i] = y;
        }
        _z1 = z1;
        _z2 = z2;
    }
}
