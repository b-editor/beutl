using System.Globalization;
using Microsoft.ML.OnnxRuntime;

namespace Beutl.Speech.VoiceIsolation;

// DPDFNet2 for 48 kHz: one spectrum in, one out, and all that it remembers in a vector. Any number of channels can run it at once.
internal sealed class DpdfNetModel : IDisposable
{
    public const int WindowSize = 960;
    public const int HopSize = WindowSize / 2;
    public const int Bins = WindowSize / 2 + 1;

    private readonly InferenceSession _session;

    public DpdfNetModel(InferenceSession session)
    {
        _session = session;
        IReadOnlyDictionary<string, string> metadata = session.ModelMetadata.CustomMetadataMap;
        InitialState = new float[int.Parse(metadata["state_size"], CultureInfo.InvariantCulture)];
        // What the averages of the levels start from; the rest starts at zero.
        int count = Fill(InitialState, metadata["erb_norm_init"]);
        Fill(InitialState.AsSpan(count), metadata["spec_norm_init"]);
    }

    public float[] InitialState { get; }

    public void Run(RunOptions options, IReadOnlyCollection<OrtValue> inputs, IReadOnlyCollection<OrtValue> outputs)
        => _session.Run(options, s_inputNames, inputs, s_outputNames, outputs);

    public void Dispose() => _session.Dispose();

    private static readonly string[] s_inputNames = ["spec", "state_in"];
    private static readonly string[] s_outputNames = ["spec_e", "state_out"];

    private static int Fill(Span<float> target, string values)
    {
        int count = 0;
        foreach (Range range in values.AsSpan().Split(','))
            target[count++] = float.Parse(values.AsSpan()[range], CultureInfo.InvariantCulture);
        return count;
    }
}
