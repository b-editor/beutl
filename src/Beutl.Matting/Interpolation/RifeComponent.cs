using System.Security.Cryptography;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Matting.Interpolation;

// RIFE, as native/matting exports it from the weights that its authors publish.
internal sealed class RifeComponent : RuntimeComponent
{
    internal const string FileName = "rife-4.25.onnx";
    private const string Version = "1";
    private const string Url = "https://github.com/b-editor/beutl/releases/download/matting-models-3/" + FileName;
    private const long Size = 11484750;
    private const string Sha256 = "7e573faf4d3bf964ddb87fbb43cdc28bdf9233eab3be80f44857af4f8299eac5";
    private static readonly ILogger s_logger = Log.CreateLogger<RifeComponent>();
    private readonly string _root;

    internal RifeComponent(string homeDirectory)
    {
        _root = Path.Combine(HomeLayout.GetPath(homeDirectory, HomeLayout.MattingModels), "rife");
    }

    public static long DownloadSize => Size;

    public override string Id => "rife";

    public override string DisplayName => "RIFE";

    internal override string Purpose => ComponentStrings.Rife_Purpose;

    internal override string IconName => "TopSpeed";

    // The analysis goes on by itself, and tells when there is something new to draw.
    public override RuntimeComponentRefresh Refresh => RuntimeComponentRefresh.None;

    private static string? OverrideFolder
        => Environment.GetEnvironmentVariable(BackgroundModelComponent.OverrideVariable) is { Length: > 0 } folder ? folder : null;

    private string Folder => Path.Combine(_root, Version);

    public string? InstalledDirectory
    {
        get
        {
            string folder = OverrideFolder ?? Folder;
            return File.Exists(Path.Combine(folder, FileName)) ? folder : null;
        }
    }

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(
            InstalledDirectory is not { } folder ? null
            : OverrideFolder == null ? new RuntimeComponentInfo(Version, folder)
            : new RuntimeComponentInfo(null, folder, RuntimeComponentOrigin.External) { CanInstall = false });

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
