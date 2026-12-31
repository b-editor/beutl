using Beutl.Language;
using Beutl.RuntimeComponents;

namespace Beutl.Speech;

// All that writes Japanese down: the recognizer, the model that times the words, and the dictionary with their pronunciations.
internal sealed class JapaneseModelComponent(string homeDirectory) : TranscriptionModelComponent(homeDirectory, "japanese")
{
    private const string AlignerFile = "phonemes.onnx";
    private const string DictionaryFolder = "dictionary";
    private const string Recognizer = "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-haas-ja-v1.5-int8/resolve/b86d934f312809ab20a0abf92c59cc2bbb0c098c/";
    private const string Aligner = "https://huggingface.co/air-air/japanese-hubert-base-phoneme-ctc-v4-ONNX/resolve/a36617c5fbf7cfde02caa067716961c03cf4d87e/";
    private const string DictionaryArchive = "open_jtalk_dic_utf_8-1.11";

    protected override IReadOnlyList<SpeechModelFile> Files { get; } =
    [
        new(Recognizer + "encoder.int8.weights", "encoder.int8.weights", 609820416, "75d89966eddd675e7d780e1e95bbd456d78e0caba82a425898dba263b31a31ae"),
        new(Recognizer + HaasModel.EncoderFile, HaasModel.EncoderFile, 42503437, "bafc370aeb5fdd521f85c329fd0798139f430f1eeb6e6c3433fc43aee386c843"),
        new(Recognizer + HaasModel.DecoderFile, HaasModel.DecoderFile, 4000983, "8ec1cfb14a591e15c4733073148c9bbf51bfa5f802b0026ce00b5609a4977ce3"),
        new(Recognizer + HaasModel.JoinerFile, HaasModel.JoinerFile, 3057993, "7c0b79d8e7191984aef2e41e30fd53e3e36c398ce8e9fbbbd621e11063064b2b"),
        new(Recognizer + HaasModel.TokensFile, HaasModel.TokensFile, 28704, "ec78b13c5d9f156cf0d5fdbd6b5aec5785680f319c92630c11d5d11b14b83a84"),
        new(Aligner + "onnx/model_q4.onnx", AlignerFile, 63010793, "0151f5bd899a86aab0d34c06dba74689e60a95e6dce0a6642b6c005b74aef630"),
        new($"https://github.com/r9y9/open_jtalk/releases/download/v1.11.1/{DictionaryArchive}.tar.gz", DictionaryFolder + ".tar.gz", 23646843,
            "fe6ba0e43542cef98339abdffd903e062008ea170b04e7e2a35da805902f382a"),
    ];

    protected override string Version => "1";

    public override string Id => "haas-ja";

    public override string DisplayName => "Haas-ja";

    internal override string Purpose => ComponentStrings.Haas_Purpose;

    public override SpeechTranscriber CreateTranscriber(string directory, string language)
        => new JapaneseTranscriber(directory, Path.Combine(directory, AlignerFile), Path.Combine(directory, DictionaryFolder));

    protected override async Task PrepareAsync(
        RuntimeComponentInstallContext context, string work, string finished, CancellationToken cancellationToken)
    {
        string archive = Path.Combine(finished, DictionaryFolder + ".tar.gz");
        string unpacked = Path.Combine(work, DictionaryFolder);
        await context.ExtractAsync(archive, unpacked, cancellationToken).ConfigureAwait(false);
        File.Delete(archive);
        Directory.Move(Path.Combine(unpacked, DictionaryArchive), Path.Combine(finished, DictionaryFolder));
    }
}
