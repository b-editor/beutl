using System.Security.Cryptography;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Matting;

// YOLOX-s, which finds people, and YuNet, which finds their faces, as their authors publish them.
internal sealed class PersonDetectorComponent : RuntimeComponent
{
    public const string PeopleFile = "yolox_s.onnx";
    public const string FacesFile = "face_detection_yunet_2026may.onnx";
    private const string Version = "1";
    private static readonly (string Url, string Name, long Size, string Sha256)[] s_files =
    [
        ("https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/" + PeopleFile, PeopleFile, 35858002,
            "c5c2d13e59ae883e6af3b45daea64af4833a4951c92d116ec270d9ddbe998063"),
        ("https://github.com/opencv/opencv_zoo/raw/48b10fa505aeb51fbd127fc60a5c660040e823b7/models/face_detection_yunet/" + FacesFile, FacesFile,
            229738, "ebafce4e3c118d6554634be5c27ab333b4c047a9a8c3faf1d7cf93101c22f0f0"),
    ];
    private static readonly ILogger s_logger = Log.CreateLogger<PersonDetectorComponent>();
    private readonly string _root;

    public PersonDetectorComponent()
        : this(BeutlEnvironment.GetHomeDirectoryPath())
    {
    }

    internal PersonDetectorComponent(string homeDirectory)
    {
        _root = Path.Combine(HomeLayout.GetPath(homeDirectory, HomeLayout.MattingModels), "yolox");
    }

    public static long DownloadSize { get; } = s_files.Sum(static file => file.Size);

    public override string Id => "yolox";

    public override string DisplayName => "YOLOX";

    internal override string Purpose => ComponentStrings.Yolox_Purpose;

    internal override string IconName => "ScanPerson";

    public override RuntimeComponentRefresh Refresh => RuntimeComponentRefresh.None;

    private string Folder => Path.Combine(_root, Version);

    public string? InstalledDirectory => HasFiles(Folder) ? Folder : null;

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(InstalledDirectory is { } directory ? new RuntimeComponentInfo(Version, directory) : null);

    public override Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed, HttpClient httpClient, CancellationToken cancellationToken)
        => Task.FromResult<RuntimeComponentRelease?>(new RuntimeComponentRelease(Version, DownloadSize));

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        string finished = Path.Combine(context.CreateWorkDirectory(_root), "models");
        Directory.CreateDirectory(finished);
        context.TotalDownloadSize = DownloadSize;
        foreach ((string url, string name, long size, string sha256) in s_files)
        {
            await context.DownloadAsync(
                new RuntimeComponentDownload(url) { Size = size, Checksum = RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, sha256) },
                Path.Combine(finished, name), cancellationToken).ConfigureAwait(false);
        }

        context.Report(RuntimeComponentInstallStage.Finishing);
        await context.MoveIntoPlaceAsync(
            finished, Folder, () => !context.IsReinstall && HasFiles(Folder), verify: null, cancellationToken).ConfigureAwait(false);
    }

    public override Task UninstallAsync(CancellationToken cancellationToken)
        => RuntimeComponentFiles.DeleteDirectoryAsync(_root, cancellationToken);

    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        RuntimeComponentFiles.DeleteUnusedVersions(_root, Folder, PeopleFile, s_logger);
        return Task.CompletedTask;
    }

    private static bool HasFiles(string folder) => s_files.All(file => File.Exists(Path.Combine(folder, file.Name)));
}
