using System.Security.Cryptography;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Matting;

// EdgeTAM, which follows the subjects that are picked, as native/matting exports it from the weights that its authors publish.
internal sealed class SubjectTrackerComponent : RuntimeComponent
{
    private const string Version = "1";
    private const string Url = "https://github.com/b-editor/beutl/releases/download/matting-models-2/";
    private static readonly (string Name, long Size, string Sha256)[] s_files =
    [
        (EdgeTamModel.EncoderFile, 10027635, "905ecad02465a7040dc8a117c79803152d8f9a30779e6bf4e753589cd351d051"),
        (EdgeTamModel.ClickFile, 11449138, "e02c35d2a1e354b237c8d719a2eddb0e8e5e0016d6cefb7b694dd0b5decc91df"),
        (EdgeTamModel.RememberFile, 3910988, "d7975971611e74d8ebfbda12b699d1eaf9dc374cdf7fbe8c6d52bcd50cc927c9"),
        (EdgeTamModel.FollowFile, 27489975, "279d9fa5383b157982d8041365ac6329e670f319ad25d86cbe9bed26008d4c98"),
    ];
    private static readonly ILogger s_logger = Log.CreateLogger<SubjectTrackerComponent>();
    private readonly string _root;

    public SubjectTrackerComponent()
        : this(BeutlEnvironment.GetHomeDirectoryPath())
    {
    }

    internal SubjectTrackerComponent(string homeDirectory)
    {
        _root = Path.Combine(HomeLayout.GetPath(homeDirectory, HomeLayout.MattingModels), "edgetam");
    }

    public static long DownloadSize => s_files.Sum(file => file.Size);

    public override string Id => "edgetam";

    public override string DisplayName => "EdgeTAM";

    internal override string Purpose => ComponentStrings.EdgeTam_Purpose;

    internal override string IconName => "CursorClick";

    public override RuntimeComponentRefresh Refresh => RuntimeComponentRefresh.Frames;

    // The folder of the files instead of the installed ones, for trying a new export. It is that of the other model too.
    private static string? OverrideFolder
        => Environment.GetEnvironmentVariable(BackgroundModelComponent.OverrideVariable) is { Length: > 0 } folder ? folder : null;

    private string Folder => Path.Combine(_root, Version);

    public string? InstalledDirectory
    {
        get
        {
            string folder = OverrideFolder ?? Folder;
            return HasFiles(folder) ? folder : null;
        }
    }

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(
            InstalledDirectory == null ? null
            : OverrideFolder is { } folder ? new RuntimeComponentInfo(null, folder, RuntimeComponentOrigin.External) { CanInstall = false }
            : new RuntimeComponentInfo(Version, Folder));

    public override Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed, HttpClient httpClient, CancellationToken cancellationToken)
        => Task.FromResult<RuntimeComponentRelease?>(new RuntimeComponentRelease(Version, DownloadSize));

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        string finished = Path.Combine(context.CreateWorkDirectory(_root), "model");
        Directory.CreateDirectory(finished);
        context.TotalDownloadSize = DownloadSize;
        foreach ((string name, long size, string sha256) in s_files)
        {
            await context.DownloadAsync(
                new RuntimeComponentDownload(Url + name)
                {
                    Size = size,
                    Checksum = RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, sha256),
                },
                Path.Combine(finished, name), cancellationToken).ConfigureAwait(false);
        }

        context.Report(RuntimeComponentInstallStage.Finishing);
        await context.MoveIntoPlaceAsync(
            finished, Folder, () => !context.IsReinstall && HasFiles(Folder), verify: null, cancellationToken)
            .ConfigureAwait(false);
    }

    public override Task UninstallAsync(CancellationToken cancellationToken)
        => RuntimeComponentFiles.DeleteDirectoryAsync(_root, cancellationToken);

    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        RuntimeComponentFiles.DeleteUnusedVersions(_root, Folder, EdgeTamModel.EncoderFile, s_logger);
        return Task.CompletedTask;
    }

    private static bool HasFiles(string folder) => s_files.All(file => File.Exists(Path.Combine(folder, file.Name)));
}
