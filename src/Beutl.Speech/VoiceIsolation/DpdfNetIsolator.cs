using Beutl.Audio.VoiceIsolation;
using Microsoft.ML.OnnxRuntime;

namespace Beutl.Speech.VoiceIsolation;

// One channel that goes through DpdfNetModel.
internal sealed class DpdfNetIsolator : IVoiceIsolator
{
    // The model hears two windows more before it answers, and a window is complete with the hop after its middle.
    private const int DelayInHops = 5;

    private static readonly float[] s_window = CreateWindow();

    private readonly DpdfNetModel _model;
    private readonly RealFft _fft = new(DpdfNetModel.WindowSize);
    private readonly float[] _frame = new float[DpdfNetModel.WindowSize];
    private readonly float[] _previous = new float[DpdfNetModel.HopSize];
    private readonly float[] _overlap = new float[DpdfNetModel.HopSize];
    private readonly float[] _spectrum = new float[DpdfNetModel.Bins * 2];
    private readonly float[] _voice = new float[DpdfNetModel.Bins * 2];
    private readonly float[][] _states;
    private readonly RunOptions _options = new();
    private readonly OrtValue[] _values;
    // The model reads one state and writes the other, and then they change places.
    private readonly OrtValue[][] _inputs;
    private readonly OrtValue[][] _outputs;
    private int _current;

    public DpdfNetIsolator(DpdfNetModel model)
    {
        _model = model;
        _states = [new float[model.InitialState.Length], new float[model.InitialState.Length]];
        long[] spectrumShape = [1, 1, DpdfNetModel.Bins, 2];
        long[] stateShape = [model.InitialState.Length];
        OrtValue spectrum = OrtValue.CreateTensorValueFromMemory(_spectrum, spectrumShape);
        OrtValue voice = OrtValue.CreateTensorValueFromMemory(_voice, spectrumShape);
        OrtValue first = OrtValue.CreateTensorValueFromMemory(_states[0], stateShape);
        OrtValue second = OrtValue.CreateTensorValueFromMemory(_states[1], stateShape);
        _values = [spectrum, voice, first, second];
        _inputs = [[spectrum, first], [spectrum, second]];
        _outputs = [[voice, second], [voice, first]];
        Reset();
    }

    public int BlockSize => DpdfNetModel.HopSize;

    public int Delay => DelayInHops * DpdfNetModel.HopSize;

    public void Process(ReadOnlySpan<float> input, Span<float> output)
    {
        const int Hop = DpdfNetModel.HopSize;
        for (int i = 0; i < Hop; i++)
        {
            _frame[i] = _previous[i] * s_window[i];
            _frame[Hop + i] = input[i] * s_window[Hop + i];
        }

        input[..Hop].CopyTo(_previous);
        _fft.Forward(_frame, _spectrum);
        _model.Run(_options, _inputs[_current], _outputs[_current]);
        _current = 1 - _current;
        _fft.Inverse(_voice, _frame);
        // The squares of the two halves of the window add up to one.
        for (int i = 0; i < Hop; i++)
        {
            output[i] = _overlap[i] + _frame[i] * s_window[i];
            _overlap[i] = _frame[Hop + i] * s_window[Hop + i];
        }
    }

    public void CopyFrom(IVoiceIsolator other)
    {
        var from = (DpdfNetIsolator)other;
        from._previous.CopyTo(_previous, 0);
        from._overlap.CopyTo(_overlap, 0);
        from._states[from._current].CopyTo(_states[_current], 0);
    }

    public void Reset()
    {
        Array.Clear(_previous);
        Array.Clear(_overlap);
        _model.InitialState.CopyTo(_states[_current], 0);
    }

    public void Dispose()
    {
        foreach (OrtValue value in _values)
            value.Dispose();
        _options.Dispose();
    }

    // The window of Vorbis.
    private static float[] CreateWindow()
    {
        var window = new float[DpdfNetModel.WindowSize];
        for (int i = 0; i < window.Length; i++)
        {
            double sine = Math.Sin(Math.PI * (i + 0.5) / window.Length);
            window[i] = (float)Math.Sin(0.5 * Math.PI * sine * sine);
        }

        return window;
    }
}
