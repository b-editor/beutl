using System.Security.Cryptography;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Matting;

// BiRefNet lite, as native/matting exports it from the weights that its authors publish.
internal sealed class BackgroundModelComponent : RuntimeComponent
{
    // The folder of the file instead of the installed one, for trying a new export.
    internal const string OverrideVariable = "BEUTL_MATTING_MODELS";
    internal const string FileName = "birefnet-lite-768.onnx";
    private const string Version = "1";
    private const string Url = "https://github.com/b-editor/beutl/releases/download/matting-models-1/" + FileName;
    private const long Size = 94447614;
    private const string Sha256 = "d2e20ba9d3b63276364efbb906b82cda7b9f54405b26c1fce4351de19de7dc7a";
    private static readonly ILogger s_logger = Log.CreateLogger<BackgroundModelComponent>();
    private readonly string _root;

    public BackgroundModelComponent()
        : this(BeutlEnvironment.GetHomeDirectoryPath())
    {
    }

    internal BackgroundModelComponent(string homeDirectory)
    {
        _root = Path.Combine(HomeLayout.GetPath(homeDirectory, HomeLayout.MattingModels), "birefnet");
    }

    public static long DownloadSize => Size;

    public override string Id => "birefnet";

    public override string DisplayName => "BiRefNet";

    internal override string Purpose => ComponentStrings.BiRefNet_Purpose;

    internal override string IconName => "PersonSquare";

    public override RuntimeComponentRefresh Refresh => RuntimeComponentRefresh.Frames;

    private static string? OverrideFolder
        => Environment.GetEnvironmentVariable(OverrideVariable) is { Length: > 0 } folder ? folder : null;

    private string Folder => Path.Combine(_root, Version);

    public string? InstalledFile
    {
        get
        {
            string file = Path.Combine(OverrideFolder ?? Folder, FileName);
            return File.Exists(file) ? file : null;
        }
    }

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(
            InstalledFile == null ? null
            : OverrideFolder is { } folder ? new RuntimeComponentInfo(null, folder, RuntimeComponentOrigin.External) { CanInstall = false }
            : new RuntimeComponentInfo(Version, Folder));

    public override Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed, HttpClient httpClient, CancellationToken cancellationToken)
        => Task.FromResult<RuntimeComponentRelease?>(new RuntimeComponentRelease(Version, Size));

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        string finished = Path.Combine(context.CreateWorkDirectory(_root), "model");
        Directory.CreateDirectory(finished);
        await context.DownloadAsync(
            new RuntimeComponentDownload(Url) { Size = Size, Checksum = RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, Sha256) },
            Path.Combine(finished, FileName), cancellationToken).ConfigureAwait(false);
        context.Report(RuntimeComponentInstallStage.Finishing);
        await context.MoveIntoPlaceAsync(
            finished, Folder, () => !context.IsReinstall && File.Exists(Path.Combine(Folder, FileName)), verify: null, cancellationToken)
            .ConfigureAwait(false);
    }

    public override Task UninstallAsync(CancellationToken cancellationToken)
        => RuntimeComponentFiles.DeleteDirectoryAsync(_root, cancellationToken);

    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        RuntimeComponentFiles.DeleteUnusedVersions(_root, Folder, FileName, s_logger);
        return Task.CompletedTask;
    }
}
