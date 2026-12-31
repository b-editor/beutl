using System.Security.Cryptography;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Speech;

// All that writes Japanese down: the recognizer, the model that times the words, and the dictionary with their pronunciations. Each file is
// pinned to a revision of its publisher and checked.
internal sealed class SpeechModelComponent : RuntimeComponent
{
    public const string AlignerFile = "phonemes.onnx";
    public const string DictionaryFolder = "dictionary";
    private const string MarkerName = "beutl-speech.json";
    private const string Version = "1";
    private const string Recognizer = "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-haas-ja-v1.5-int8/resolve/b86d934f312809ab20a0abf92c59cc2bbb0c098c/";
    private const string Aligner = "https://huggingface.co/air-air/japanese-hubert-base-phoneme-ctc-v4-ONNX/resolve/a36617c5fbf7cfde02caa067716961c03cf4d87e/";
    private const string DictionaryArchive = "open_jtalk_dic_utf_8-1.11";

    private static readonly (string Url, string Name, long Size, string Sha256)[] s_files =
    [
        (Recognizer + "encoder.int8.weights", "encoder.int8.weights", 609820416, "75d89966eddd675e7d780e1e95bbd456d78e0caba82a425898dba263b31a31ae"),
        (Recognizer + HaasModel.EncoderFile, HaasModel.EncoderFile, 42503437, "bafc370aeb5fdd521f85c329fd0798139f430f1eeb6e6c3433fc43aee386c843"),
        (Recognizer + HaasModel.DecoderFile, HaasModel.DecoderFile, 4000983, "8ec1cfb14a591e15c4733073148c9bbf51bfa5f802b0026ce00b5609a4977ce3"),
        (Recognizer + HaasModel.JoinerFile, HaasModel.JoinerFile, 3057993, "7c0b79d8e7191984aef2e41e30fd53e3e36c398ce8e9fbbbd621e11063064b2b"),
        (Recognizer + HaasModel.TokensFile, HaasModel.TokensFile, 28704, "ec78b13c5d9f156cf0d5fdbd6b5aec5785680f319c92630c11d5d11b14b83a84"),
        (Aligner + "onnx/model_q4.onnx", AlignerFile, 63010793, "0151f5bd899a86aab0d34c06dba74689e60a95e6dce0a6642b6c005b74aef630"),
        ($"https://github.com/r9y9/open_jtalk/releases/download/v1.11.1/{DictionaryArchive}.tar.gz", DictionaryFolder + ".tar.gz", 23646843,
            "fe6ba0e43542cef98339abdffd903e062008ea170b04e7e2a35da805902f382a"),
    ];

    private static readonly ILogger s_logger = Log.CreateLogger<SpeechModelComponent>();
    private readonly string _root;

    public SpeechModelComponent()
        : this(BeutlEnvironment.GetHomeDirectoryPath())
    {
    }

    internal SpeechModelComponent(string homeDirectory)
    {
        _root = Path.Combine(HomeLayout.GetPath(homeDirectory, HomeLayout.SpeechModels), "japanese");
    }

    public static long DownloadSize { get; } = s_files.Sum(static file => file.Size);

    public override string Id => "haas-ja";

    public override string DisplayName => "Haas-ja";

    internal override string Purpose => ComponentStrings.Haas_Purpose;

    internal override string IconName => "TextQuote";

    public override RuntimeComponentRefresh Refresh => RuntimeComponentRefresh.None;

    private string Folder => Path.Combine(_root, Version);

    // The marker is written last.
    public string? InstalledDirectory => File.Exists(Path.Combine(Folder, MarkerName)) ? Folder : null;

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(InstalledDirectory is { } directory ? new RuntimeComponentInfo(Version, directory) : null);

    public override Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed, HttpClient httpClient, CancellationToken cancellationToken)
        => Task.FromResult<RuntimeComponentRelease?>(new RuntimeComponentRelease(Version, DownloadSize));

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        string work = context.CreateWorkDirectory(_root);
        string finished = Path.Combine(work, "models");
        Directory.CreateDirectory(finished);
        context.TotalDownloadSize = DownloadSize;
        foreach ((string url, string name, long size, string sha256) in s_files)
        {
            await context.DownloadAsync(
                new RuntimeComponentDownload(url) { Size = size, Checksum = RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, sha256) },
                Path.Combine(finished, name), cancellationToken).ConfigureAwait(false);
        }

        string archive = Path.Combine(finished, DictionaryFolder + ".tar.gz");
        string unpacked = Path.Combine(work, DictionaryFolder);
        await context.ExtractAsync(archive, unpacked, cancellationToken).ConfigureAwait(false);
        File.Delete(archive);
        Directory.Move(Path.Combine(unpacked, DictionaryArchive), Path.Combine(finished, DictionaryFolder));
        context.Report(RuntimeComponentInstallStage.Finishing);
        await File.WriteAllTextAsync(Path.Combine(finished, MarkerName), "{}", cancellationToken).ConfigureAwait(false);
        await context.MoveIntoPlaceAsync(
            finished, Folder, () => !context.IsReinstall && InstalledDirectory != null, verify: null, cancellationToken).ConfigureAwait(false);
    }

    public override Task UninstallAsync(CancellationToken cancellationToken)
        => RuntimeComponentFiles.DeleteDirectoryAsync(_root, cancellationToken);

    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        RuntimeComponentFiles.DeleteUnusedVersions(_root, Folder, MarkerName, s_logger);
        return Task.CompletedTask;
    }
}
