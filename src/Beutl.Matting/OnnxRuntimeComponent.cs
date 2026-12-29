using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Matting;

// ONNX Runtime as Microsoft publishes it, with what runs models on the graphics card: DirectML on Windows, the plugin for WebGPU elsewhere.
internal sealed class OnnxRuntimeComponent : RuntimeComponent
{
    internal const string MarkerName = "beutl-onnxruntime.json";
    private static readonly ILogger s_logger = Log.CreateLogger<OnnxRuntimeComponent>();
    private readonly string _root;
    private readonly OnnxRuntimeDistribution? _distribution;

    public OnnxRuntimeComponent()
        : this(BeutlEnvironment.GetHomeDirectoryPath(), OnnxRuntimeDistribution.Current)
    {
    }

    internal OnnxRuntimeComponent(string homeDirectory, OnnxRuntimeDistribution? distribution)
    {
        _root = HomeLayout.GetPath(homeDirectory, HomeLayout.OnnxRuntime);
        _distribution = distribution;
    }

    public override string Id => "onnxruntime";

    public override string DisplayName => "ONNX Runtime";

    internal override string Purpose => ComponentStrings.OnnxRuntime_Purpose;

    internal override string IconName => "BrainCircuit";

    public override RuntimeComponentRefresh Refresh => RuntimeComponentRefresh.Frames;

    // Null where Microsoft publishes none, as for Macs with an Intel processor.
    public string? InstalledDirectory
        => _distribution is { } distribution && IsComplete(GetDirectory(distribution)) ? GetDirectory(distribution) : null;

    public bool IsAvailable => _distribution != null;

    public long DownloadSize => _distribution?.Files.Sum(file => file.Size) ?? 0;

    public void MarkUsed() => RuntimeComponentFiles.MarkUsed(Path.Combine(InstalledDirectory!, MarkerName));

    public override RuntimeComponentFailure? FindObstacle()
        => _distribution == null
            ? new RuntimeComponentFailure(
                RuntimeComponentFailureKind.Unsupported, "ONNX Runtime is not published for this operating system and processor.")
            : null;

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(InstalledDirectory is { } directory ? new RuntimeComponentInfo(_distribution!.Version, directory) : null);

    // Beutl runs on the pinned version only, so there is no newer one to offer.
    public override Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed, HttpClient httpClient, CancellationToken cancellationToken)
        => Task.FromResult(
            _distribution is { } distribution ? new RuntimeComponentRelease(distribution.Version, distribution.Files.Sum(file => file.Size)) : null);

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        OnnxRuntimeDistribution distribution = _distribution ?? throw new PlatformNotSupportedException("ONNX Runtime is not published here.");
        string work = context.CreateWorkDirectory(_root);
        string finished = Path.Combine(work, "onnxruntime");
        Directory.CreateDirectory(finished);
        context.TotalDownloadSize = DownloadSize;
        for (int i = 0; i < distribution.Files.Count; i++)
        {
            OnnxRuntimeFile file = distribution.Files[i];
            string archive = Path.Combine(work, $"{i}{file.Extension}");
            await context.DownloadAsync(
                new RuntimeComponentDownload(file.Url)
                {
                    Size = file.Size,
                    Checksum = RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, file.Sha256),
                },
                archive, cancellationToken).ConfigureAwait(false);
            string unpacked = Path.Combine(work, $"{i}");
            await context.ExtractAsync(archive, unpacked, cancellationToken).ConfigureAwait(false);
            File.Delete(archive);
            foreach ((string from, string to) in file.Contents)
                File.Move(Path.Combine(unpacked, from), Path.Combine(finished, to), overwrite: true);
        }

        context.Report(RuntimeComponentInstallStage.Finishing);
        await File.WriteAllTextAsync(
            Path.Combine(finished, MarkerName), JsonSerializer.Serialize(new { version = distribution.Version }), cancellationToken)
            .ConfigureAwait(false);
        string directory = GetDirectory(distribution);
        await context.MoveIntoPlaceAsync(
            finished, directory, () => !context.IsReinstall && IsComplete(directory), verify: null, cancellationToken).ConfigureAwait(false);
    }

    public override Task UninstallAsync(CancellationToken cancellationToken)
        => RuntimeComponentFiles.DeleteDirectoryAsync(_root, cancellationToken);

    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        if (_distribution is { } distribution)
            RuntimeComponentFiles.DeleteUnusedVersions(_root, GetDirectory(distribution), MarkerName, s_logger);
        return Task.CompletedTask;
    }

    private string GetDirectory(OnnxRuntimeDistribution distribution) => Path.Combine(_root, $"{distribution.Version}-{distribution.Platform}");

    // The marker is written last.
    private static bool IsComplete(string directory)
        => File.Exists(Path.Combine(directory, MarkerName)) && File.Exists(Path.Combine(directory, OnnxRuntimeLibrary.LibraryName));
}

// Contents has the paths of the wanted files in the archive, and their names once installed.
internal sealed record OnnxRuntimeFile(string Url, string Extension, long Size, string Sha256, params (string From, string To)[] Contents);

internal sealed record OnnxRuntimeDistribution(string Version, string Platform, IReadOnlyList<OnnxRuntimeFile> Files)
{
    // The managed assembly is 1.24.4 everywhere, the last version with DirectML, and works with every later library.
    private const string Version_ = "1.32.0";
    private const string WindowsVersion = "1.24.4";
    private const string Releases = "https://github.com/microsoft/onnxruntime/releases/download/v" + Version_ + "/onnxruntime-";
    private const string PyPI = "https://files.pythonhosted.org/packages/";
    private const string WebGpu = "onnxruntime_ep_webgpu-0.6.0";

    public static OnnxRuntimeDistribution? Current { get; } = Get(
        OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsLinux() ? "linux" : "",
        RuntimeInformation.ProcessArchitecture);

    internal static OnnxRuntimeDistribution? Get(string system, Architecture architecture) => (system, architecture) switch
    {
        ("osx", Architecture.Arm64) => new(Version_, "osx-arm64",
        [
            Library("osx-arm64", 38721388, "8ddca23f532b9d4fbb279ba9b08dab6c0ac94fdc9aec2eb44a1db7049216c043", "libonnxruntime.1.32.0.dylib", "libonnxruntime.dylib"),
            Plugin("b7/36/87398c782af00f7f49efbff0b2e17f650b22788939e9b440a3e576ff73db", "macosx_14_0_universal2", 5069045,
                "a4cb7f57f74dcebf6b420413dbc6c7624fa8153ff546dbff2a21109935274cc5", "libonnxruntime_providers_webgpu.dylib"),
        ]),
        ("linux", Architecture.X64) => new(Version_, "linux-x64",
        [
            Library("linux-x64", 13425244, "bb169b7e374731730d2ae406fb39de7be4b315f413a9132efe896261c31bb503", "libonnxruntime.so.1.32.0", "libonnxruntime.so"),
            Plugin("98/57/656e7b4071d754674fc9f749bcd9dc0229efc685b084ca71932a34d7cad4", "manylinux_2_28_x86_64", 7244584,
                "791d991f2779ae23cdd273d4689413e798080cfa4b736012ec53da8cd14a7c79", "libonnxruntime_providers_webgpu.so"),
        ]),
        ("linux", Architecture.Arm64) => new(Version_, "linux-arm64",
        [
            Library("linux-aarch64", 11167120, "81a46251dd90da4122f4b9ceb4433f836fbc79ee1eddffca7c09033af81a1939", "libonnxruntime.so.1.32.0", "libonnxruntime.so"),
            Plugin("0b/03/9386f307447c5805774f8a870bd1eb0e853db0848a3213d419e17f6f113c", "manylinux_2_28_aarch64", 6404194,
                "974d8d2cdc280bdb962ef19a306e5bd98ed17bfdfd40c8f540010fb48283740a", "libonnxruntime_providers_webgpu.so"),
        ]),
        ("win", Architecture.X64) => new(WindowsVersion, "win-x64",
        [
            WindowsLibrary("win-x64"),
            // The package of DirectML itself is 200 MB, for a library that this one of 25 MB has as well.
            new(PyPI + "88/ea/33814eb0ec96775eda4c1d30b0d86e91d7d2cd0d84c66d3915aef0e06fa3/onnxruntime_directml-1.24.4-cp312-cp312-win_amd64.whl",
                ".zip", 25111930, "f2ecb68b7b7b259d2ef3112ae760149f9b5a1e7c0fbb73d539da6250a648a614",
                ("onnxruntime/capi/DirectML.dll", OnnxRuntimeLibrary.DirectMLLibraryName)),
        ]),
        // Nobody publishes DirectML for it in a small package. The processor does it.
        ("win", Architecture.Arm64) => new(WindowsVersion, "win-arm64", [WindowsLibrary("win-arm64")]),
        _ => null,
    };

    private static OnnxRuntimeFile Library(string platform, long size, string sha256, string library, string name)
    {
        string folder = $"onnxruntime-{platform}-{Version_}";
        return new(
            $"{Releases}{platform}-{Version_}.tgz", ".tgz", size, sha256,
            ($"{folder}/lib/{library}", name), ($"{folder}/LICENSE", "LICENSE"), ($"{folder}/ThirdPartyNotices.txt", "ThirdPartyNotices.txt"));
    }

    private static OnnxRuntimeFile Plugin(string folder, string platform, long size, string sha256, string library)
        => new($"{PyPI}{folder}/{WebGpu}-py3-none-{platform}.whl", ".zip", size, sha256,
            ($"onnxruntime_ep_webgpu/{library}", library),
            ($"{WebGpu}.dist-info/licenses/ThirdPartyNotices.txt", "ThirdPartyNotices-WebGPU.txt"));

    private static OnnxRuntimeFile WindowsLibrary(string platform)
        => new("https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.directml/1.24.4/microsoft.ml.onnxruntime.directml.1.24.4.nupkg",
            ".zip", 12458649, "57e9f11b73437bef7a309496135d4c1f96b1a8e9ddba60013fa27bfc1d788681",
            ($"runtimes/{platform}/native/onnxruntime.dll", "onnxruntime.dll"), ("LICENSE", "LICENSE"),
            ("ThirdPartyNotices.txt", "ThirdPartyNotices.txt"));
}
