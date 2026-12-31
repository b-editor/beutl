using Beutl.Matting;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Beutl.Speech;

// Cohere Transcribe 2 Nano, as onnx-community exports it: hears all of the sound at once, then writes one token after another. It writes down
// what is said word for word, uh and um included, in 14 languages, and knows where in the sound the words are.
internal sealed class CohereModel : IDisposable
{
    public const string EncoderFile = "encoder_model_q4.onnx";
    public const string DecoderFile = "decoder_model_merged_q4.onnx";
    public const string TokensFile = "tokenizer.json";
    // How many of the features go into one step of the model.
    public const int Subsampling = 8;
    private const int Layers = 4;
    private const int HeadSize = 128;
    private const string EndToken = "<|endoftext|>";
    // What it writes for sound that it does not understand can go on and on.
    private const int MaximumTokens = 448;
    private const int LongestLoop = 8;
    private const int LoopTurns = 8;
    private static readonly string[] s_kinds = ["decoder.key", "decoder.value", "encoder.key", "encoder.value"];
    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;
    private readonly BpeTokenizer _tokens;
    private readonly int _end;

    public CohereModel(string directory)
    {
        _encoder = OnnxRuntimeLibrary.CreateSession(Path.Combine(directory, EncoderFile), onGpu: false);
        _decoder = OnnxRuntimeLibrary.CreateSession(Path.Combine(directory, DecoderFile), onGpu: false);
        _tokens = new BpeTokenizer(Path.Combine(directory, TokensFile));
        _end = _tokens.GetId(EndToken);
    }

    public void Dispose()
    {
        _encoder.Dispose();
        _decoder.Dispose();
    }

    // What is said in up to half a minute of sound, token by token, and what tells where the words are.
    public (IReadOnlyList<string> Pieces, WordScores Scores) Recognize(ReadOnlySpan<float> samples, string language, CancellationToken cancellationToken)
    {
        float[] bands = SpeechFeatures.Compute(samples, out int frames);
        // Moment by moment, as this model takes them.
        var features = new float[bands.Length];
        for (int band = 0; band < SpeechFeatures.Bands; band++)
        {
            for (int frame = 0; frame < frames; frame++)
                features[frame * SpeechFeatures.Bands + band] = bands[band * frames + frame];
        }

        using var options = new RunOptions();
        // A long run ends early when it is canceled.
        using CancellationTokenRegistration registration = cancellationToken.Register(() => options.Terminate = true);
        try
        {
            using OrtValue input = OrtValue.CreateTensorValueFromMemory(features, [1, frames, SpeechFeatures.Bands]);
            using IDisposableReadOnlyCollection<OrtValue> heard = _encoder.Run(
                options, ["input_features"], [input], ["last_hidden_state", "word_timestamp_logits", "word_boundary_logits"]);
            long[] shape = heard[1].GetTensorTypeAndShape().Shape;
            var scores = new WordScores(
                heard[1].GetTensorDataAsSpan<float>().ToArray(), (int)shape[1], (int)shape[2], heard[2].GetTensorDataAsSpan<float>().ToArray(), frames);
            return (Write(heard[0], language, options, cancellationToken), scores);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private IReadOnlyList<string> Write(OrtValue heard, string language, RunOptions options, CancellationToken cancellationToken)
    {
        long[] next =
        [
            .. new[] { BpeTokenizer.WordStart.ToString(), "<|startofcontext|>", "<|startoftranscript|>", "<|pnc|>", "<|verbatim|>", $"<|{language}|>" }
                .Select(token => (long)_tokens.GetId(token)),
        ];
        var written = new List<int>();
        string[] memoryNames = [.. Enumerable.Range(0, Layers).SelectMany(static layer => s_kinds.Select(kind => $"{layer}.{kind}"))];
        string[] inputs = ["input_ids", "encoder_hidden_states", .. memoryNames.Select(static name => "past_key_values." + name)];
        // What it remembers of the sound comes with the first token and stays. What it has written changes with each one.
        string[] outputs = ["logits", .. memoryNames.Select(static name => "present." + name)];
        int[] changing = [.. Enumerable.Range(0, memoryNames.Length).Where(i => memoryNames[i].Contains("decoder", StringComparison.Ordinal))];
        string[] laterOutputs = ["logits", .. changing.Select(i => "present." + memoryNames[i])];
        OrtValue[] nothing = [.. memoryNames.Select(CreateNothing)];
        IDisposableReadOnlyCollection<OrtValue>? first = null;
        IDisposableReadOnlyCollection<OrtValue>? last = null;
        try
        {
            OrtValue[] memory = nothing;
            while (written.Count < MaximumTokens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using OrtValue ids = OrtValue.CreateTensorValueFromMemory(next, [1, next.Length]);
                IDisposableReadOnlyCollection<OrtValue> results = _decoder.Run(
                    options, inputs, [ids, heard, .. memory], first == null ? outputs : laterOutputs);
                if (first == null)
                {
                    first = results;
                    memory = [.. results.Skip(1)];
                }
                else
                {
                    for (int i = 0; i < changing.Length; i++)
                        memory[changing[i]] = results[i + 1];
                    last?.Dispose();
                    last = results;
                }

                ReadOnlySpan<float> logits = results[0].GetTensorDataAsSpan<float>();
                int token = HaasModel.IndexOfLargest(logits[(logits.Length / next.Length * (next.Length - 1))..]);
                if (token == _end)
                    break;
                written.Add(token);
                if (EndLoop(written))
                    break;
                next = [token];
            }
        }
        finally
        {
            last?.Dispose();
            first?.Dispose();
            foreach (OrtValue value in nothing)
                value.Dispose();
        }

        var text = new TokenText();
        foreach (int token in written)
            text.Append(_tokens.GetToken(token));
        return text.Pieces;

        static OrtValue CreateNothing(string name)
            => OrtValue.CreateAllocatedTensorValue(
                OrtAllocator.DefaultInstance, TensorElementType.Float, [1, name.Contains("decoder", StringComparison.Ordinal) ? 4 : 8, 0, HeadSize]);
    }

    // Whether it writes the same few tokens over and over, of which one turn stays.
    internal static bool EndLoop(List<int> tokens)
    {
        for (int length = 1; length <= LongestLoop; length++)
        {
            int from = tokens.Count - length * LoopTurns;
            if (from < 0)
                return false;
            bool isLoop = true;
            for (int i = from + length; i < tokens.Count && isLoop; i++)
                isLoop = tokens[i] == tokens[i - length];
            if (!isLoop)
                continue;
            tokens.RemoveRange(from + length, tokens.Count - from - length);
            return true;
        }

        return false;
    }
}

// How likely each token is in each step of the model, as logarithms, and in each hundredth of a second how likely a word starts or ends there.
internal sealed record WordScores(float[] Tokens, int Steps, int Classes, float[] Boundaries, int Frames);
