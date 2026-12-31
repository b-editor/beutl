using Beutl.Language;
using Beutl.RuntimeComponents;

namespace Beutl.Speech;

// What writes the other languages down, all with one model.
internal sealed class MultilingualModelComponent(string homeDirectory) : TranscriptionModelComponent(homeDirectory, "multilingual")
{
    private const string Source = "https://huggingface.co/onnx-community/cohere-transcribe-2.0-nano-ONNX/resolve/772ddbc4c50b683b944afd58dc48e1bbc9040797/";

    protected override IReadOnlyList<SpeechModelFile> Files { get; } =
    [
        // The files with the weights have the names that the others look for.
        new(Source + "onnx/encoder_model_q4.onnx_data", CohereModel.EncoderFile + "_data", 423022036, "455bd3e0856f847048a851f46bdbd1ae1b4e270ba2b1f0e9268bfc94a5e4cfaa"),
        new(Source + "onnx/decoder_model_merged_q4.onnx_data", CohereModel.DecoderFile + "_data", 119590912, "f16753ba8f7be5743b85430768d2f956aee6cf88bd16ca858e2234488a385a67"),
        new(Source + "onnx/encoder_model_q4.onnx", CohereModel.EncoderFile, 963817, "785079b9d128be0c60875457f9d532d54a3877f9872a508618951c5806341030"),
        new(Source + "onnx/decoder_model_merged_q4.onnx", CohereModel.DecoderFile, 231730, "4cfefda868de8c21a6dc61f1b02866fa9a6a2a6adc665f3fa2ed7d7d4aae2a87"),
        new(Source + "tokenizer.json", CohereModel.TokensFile, 1816684, "e1d0e811976d86979b8d4320d26b52c626b45588b1d9bb39846613bdb054fee5"),
        new(Source + "alignment_tokenizer/tokenizer.json", WordAligner.TokensFile, 1640211, "408e25243b93fe1e1bf62eb77bc2dece0e969f2a9175d95b0b0ba98aaea40801"),
    ];

    protected override string Version => "1";

    public override string Id => "cohere-transcribe-nano";

    public override string DisplayName => "Cohere Transcribe 2 Nano";

    internal override string Purpose => ComponentStrings.CohereTranscribe_Purpose;

    public override SpeechTranscriber CreateTranscriber(string directory, string language) => new MultilingualTranscriber(directory, language);

    protected override async Task PrepareAsync(
        RuntimeComponentInstallContext context, string work, string finished, CancellationToken cancellationToken)
    {
        foreach (string name in new[] { CohereModel.EncoderFile, CohereModel.DecoderFile })
        {
            string file = Path.Combine(finished, name);
            byte[] model = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
            await File.WriteAllBytesAsync(file, OnnxGraphFile.WithIntegerProducts(model), cancellationToken).ConfigureAwait(false);
        }
    }
}
