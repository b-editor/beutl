using System.Buffers;
using System.Text;
using Beutl.Matting;
using Microsoft.ML.OnnxRuntime;

namespace Beutl.Speech;

// Haas-ja v1.5 by Third Intelligence, as sherpa-onnx exports it: a transducer that says with each token how far it goes on. It writes down
// what is said word for word, えー and あの included, which the other models for Japanese leave out.
internal sealed class HaasModel : IDisposable
{
    public const string EncoderFile = "encoder.int8.onnx";
    public const string DecoderFile = "decoder.int8.onnx";
    public const string JoinerFile = "joiner.int8.onnx";
    public const string TokensFile = "tokens.txt";
    // 1 leaves out filler words and what was said twice.
    private const int VerbatimMode = 0;
    private const int StateLayers = 2;
    private const int StateSize = 20480;
    private const int MaximumTokensPerStep = 5;
    // Beyond the end, for the last words to come out.
    private const int Tail = SpeechFeatures.SampleRate;
    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;
    private readonly InferenceSession _joiner;
    private readonly string[] _tokens;

    public HaasModel(string directory)
    {
        _encoder = OnnxRuntimeLibrary.CreateSession(Path.Combine(directory, EncoderFile), onGpu: false);
        _decoder = CreateSmallSession(Path.Combine(directory, DecoderFile));
        _joiner = CreateSmallSession(Path.Combine(directory, JoinerFile));
        _tokens = [.. File.ReadLines(Path.Combine(directory, TokensFile)).Where(static line => line.Length > 0)
            .Select(static line => line.LastIndexOf(' ') is > 0 and int at ? line[..at] : line)];
    }

    public void Dispose()
    {
        _encoder.Dispose();
        _decoder.Dispose();
        _joiner.Dispose();
    }

    // What is said in up to half a minute of sound.
    public string Recognize(ReadOnlySpan<float> samples, CancellationToken cancellationToken)
    {
        var padded = new float[samples.Length + Tail];
        samples.CopyTo(padded);
        float[] features = SpeechFeatures.Compute(padded, out int frames);
        using var options = new RunOptions();
        // A long run ends early when it is canceled.
        using CancellationTokenRegistration registration = cancellationToken.Register(() => options.Terminate = true);
        try
        {
            using OrtValue audio = OrtValue.CreateTensorValueFromMemory(features, [1, SpeechFeatures.Bands, frames]);
            using OrtValue length = OrtValue.CreateTensorValueFromMemory(new long[] { frames }, [1]);
            using IDisposableReadOnlyCollection<OrtValue> encoded = _encoder.Run(
                options, ["audio_signal", "length"], [audio, length], ["outputs"]);
            return Decode(encoded[0], options, cancellationToken);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private string Decode(OrtValue encoded, RunOptions options, CancellationToken cancellationToken)
    {
        long[] shape = encoded.GetTensorTypeAndShape().Shape;
        (int size, int steps) = ((int)shape[1], (int)shape[2]);
        ReadOnlySpan<float> values = encoded.GetTensorDataAsSpan<float>();
        int blank = _tokens.Length - 1;
        var text = new TokenText();
        var step = new float[size];
        using OrtValue stepValue = OrtValue.CreateTensorValueFromMemory(step, [1, size, 1]);
        using var state = new DecoderState(_decoder, options);
        state.Advance(blank);
        int tokensHere = 0;
        for (int at = 0; at < steps;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < size; i++)
                step[i] = values[i * steps + at];
            using IDisposableReadOnlyCollection<OrtValue> joined = _joiner.Run(
                options, _joiner.InputNames, [stepValue, state.Output], _joiner.OutputNames);
            ReadOnlySpan<float> scores = joined[0].GetTensorDataAsSpan<float>();
            int token = IndexOfLargest(scores[.._tokens.Length]);
            int duration = IndexOfLargest(scores[_tokens.Length..]);
            if (token != blank)
            {
                text.Append(_tokens[token]);
                state.Advance(token);
                tokensHere++;
            }

            if (duration > 0)
                tokensHere = 0;
            if (tokensHere >= MaximumTokensPerStep || (token == blank && duration == 0))
            {
                tokensHere = 0;
                duration = 1;
            }

            at += duration;
        }

        return text.ToString();
    }

    private static int IndexOfLargest(ReadOnlySpan<float> values)
    {
        int best = 0;
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] > values[best])
                best = i;
        }

        return best;
    }

    // They run hundreds of times a second, for which threads cost more than they bring.
    private static InferenceSession CreateSmallSession(string path)
    {
        using var options = new SessionOptions
        {
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            IntraOpNumThreads = 1,
        };
        return new InferenceSession(path, options);
    }

    private sealed class DecoderState(InferenceSession decoder, RunOptions options) : IDisposable
    {
        private readonly int[] _token = new int[1];
        private readonly int[] _one = [1];
        private readonly int[] _mode = [VerbatimMode];
        private IDisposableReadOnlyCollection<OrtValue>? _outputs;

        public OrtValue Output => _outputs![0];

        public void Advance(int token)
        {
            _token[0] = token;
            using OrtValue target = OrtValue.CreateTensorValueFromMemory(_token, [1, 1]);
            using OrtValue length = OrtValue.CreateTensorValueFromMemory(_one, [1]);
            using OrtValue mode = OrtValue.CreateTensorValueFromMemory(_mode, [1]);
            IDisposableReadOnlyCollection<OrtValue>? previous = _outputs;
            using OrtValue? first = previous == null ? CreateEmptyState() : null;
            using OrtValue? second = previous == null ? CreateEmptyState() : null;
            _outputs = decoder.Run(
                options, ["targets", "target_length", "state0", "state1", "mode"],
                [target, length, first ?? previous![1], second ?? previous![2], mode],
                ["decoder_out", "next_state0", "next_state1"]);
            previous?.Dispose();
        }

        public void Dispose() => _outputs?.Dispose();

        private static OrtValue CreateEmptyState()
            => OrtValue.CreateTensorValueFromMemory(new float[StateLayers * StateSize], [StateLayers, 1, StateSize]);
    }

    // Characters that have no token of their own come as the bytes of UTF-8, such as <0xE6>.
    private sealed class TokenText
    {
        private readonly StringBuilder _text = new();
        private readonly ArrayBufferWriter<byte> _bytes = new();

        public void Append(string token)
        {
            if (token is ['<', '0', 'x', _, _, '>'])
            {
                _bytes.Write([Convert.ToByte(token[3..5], 16)]);
                return;
            }

            Flush();
            if (!token.StartsWith('<'))
                _text.Append(token.Replace('▁', ' '));
        }

        public override string ToString()
        {
            Flush();
            return _text.ToString().Trim();
        }

        private void Flush()
        {
            if (_bytes.WrittenCount == 0)
                return;
            _text.Append(Encoding.UTF8.GetString(_bytes.WrittenSpan));
            _bytes.Clear();
        }
    }
}
