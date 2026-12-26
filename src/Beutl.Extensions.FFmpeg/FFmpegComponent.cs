using System.Text.RegularExpressions;
using Beutl.FFmpegIpc;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;
using Strings = Beutl.Extensions.FFmpeg.Properties.Strings;

namespace Beutl.Extensions.FFmpeg;

// The libraries that the FFmpeg worker reads and writes media with. The worker finds them itself, in the folder of the Beutl home that
// this installs them in first and then where the operating system has them, so what is installed is what the worker says that it loaded.
internal sealed partial class FFmpegComponent : RuntimeComponent
{
    internal const string ComponentId = "ffmpeg";
    private const string HomebrewFormula = "ffmpeg@8";

    private static readonly ILogger s_logger = Log.CreateLogger<FFmpegComponent>();

    private readonly string _homeDirectory;

    // Extensions look for the program and the libraries in it too, so its files stay where they are.
    private readonly string _directory;

    // What the builds for this machine are named. Null on macOS, where Homebrew has them.
    private readonly Regex? _builds;
    private readonly LoadLibraries _load;

    public FFmpegComponent()
        : this(BeutlEnvironment.GetHomeDirectoryPath(), FFmpegBuilds.CurrentPattern, LoadInWorkerAsync) { }

    internal FFmpegComponent(string homeDirectory, Regex? builds, LoadLibraries load)
    {
        _homeDirectory = homeDirectory;
        _directory = Path.Combine(homeDirectory, "ffmpeg");
        _builds = builds;
        _load = load;
    }

    // Has the shared worker or one of its own load the libraries, and gives their version as FFmpeg writes it and the folder they are in.
    // Fails with an FFmpegLibrariesNotFoundException when there are none.
    internal delegate Task<(string? Version, string? Directory)> LoadLibraries(
        bool isShared,
        CancellationToken cancellationToken
    );

    public override string Id => ComponentId;

    public override string DisplayName => "FFmpeg";

    internal override string Purpose => ComponentStrings.FFmpeg_Purpose;

    internal override string IconName => "VideoClip";

    // Homebrew installs it without a question. To install Homebrew takes the password of an administrator, so that waits for the user.
    public override RuntimeComponentAutoInstall AutoInstall =>
        _builds is not null || Homebrew.FindExecutable() is not null
            ? RuntimeComponentAutoInstall.AtStartup
            : RuntimeComponentAutoInstall.Never;

    public override RuntimeComponentRefresh Refresh => RuntimeComponentRefresh.Media;

    public override RuntimeComponentFailure? FindObstacle() =>
        _builds is not null || OperatingSystem.IsMacOS()
            ? null
            : new RuntimeComponentFailure(
                RuntimeComponentFailureKind.Unsupported,
                "FFmpeg is not offered for this operating system and processor."
            );

    public override async Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
    {
        try
        {
            (string? version, string? directory) = await _load(isShared: true, cancellationToken).ConfigureAwait(false);
            return Describe(version, directory);
        }
        catch (FFmpegLibrariesNotFoundException)
        {
            FFmpegLibraryState.MarkMissingIfNeeded();
            return null;
        }
    }

    internal RuntimeComponentInfo Describe(string? version, string? directory)
    {
        string? number =
            version is not null && LeadingVersion().Match(version) is { Success: true } match
                ? match.Groups[1].Value
                : null;
        return directory switch
        {
            null => new RuntimeComponentInfo(number, null, RuntimeComponentOrigin.External),
            _ when IsIn(directory, _directory) => new RuntimeComponentInfo(number, _directory),
            _ when IsIn(directory, AppContext.BaseDirectory) => new RuntimeComponentInfo(
                number,
                null,
                RuntimeComponentOrigin.Bundled
            ),
            _ when OperatingSystem.IsMacOS() && Homebrew.Owns(directory) => new RuntimeComponentInfo(
                number,
                directory,
                RuntimeComponentOrigin.PackageManager
            )
            {
                Provider = "Homebrew",
            },
            _ => new RuntimeComponentInfo(number, directory, RuntimeComponentOrigin.External),
        };
    }

    public override async Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed,
        HttpClient httpClient,
        CancellationToken cancellationToken
    )
    {
        // Who installed the others updates them.
        if (installed is { Origin: not (RuntimeComponentOrigin.Beutl or RuntimeComponentOrigin.PackageManager) })
            return null;
        if (_builds is null)
        {
            string? version = await Homebrew
                .FindVersionAsync(httpClient, HomebrewFormula, cancellationToken)
                .ConfigureAwait(false);
            return new RuntimeComponentRelease(version, null, IsNewer(version, installed));
        }

        FFmpegBuild build = await FFmpegBuilds.FindAsync(httpClient, _builds, cancellationToken).ConfigureAwait(false);
        return new RuntimeComponentRelease(build.Version, build.Download.Size, IsNewer(build.Version, installed));
    }

    // The builds are made anew every day from the same version, so only another version is an update.
    internal static bool IsNewer(string? version, RuntimeComponentInfo? installed) =>
        Version.TryParse(version, out Version? offered)
        && Version.TryParse(installed?.Version, out Version? current)
        && offered > current;

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        try
        {
            if (_builds is null)
            {
                await Homebrew.InstallAsync(context, HomebrewFormula, cancellationToken).ConfigureAwait(false);
                context.Report(RuntimeComponentInstallStage.Finishing);
                await FFmpegWorkerProcess
                    .WhileDecodingStoppedAsync(() => VerifyAsync(cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                string prepared = await PrepareBuildAsync(context, _builds, cancellationToken).ConfigureAwait(false);
                await FFmpegWorkerProcess
                    .WhileDecodingStoppedAsync(
                        () => MoveIntoPlaceAsync(context, prepared, cancellationToken),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // What was there before may be there again, which those who wait for FFmpeg are to know.
            await LookAgainAsync().ConfigureAwait(false);
            throw;
        }

        FFmpegWorkerCodecCache.Invalidate();
        FFmpegLibraryState.MarkInstalled();
    }

    public override async Task UninstallAsync(CancellationToken cancellationToken)
    {
        await FFmpegWorkerProcess
            .WhileDecodingStoppedAsync(
                () => RuntimeComponentFiles.DeleteDirectoryAsync(_directory, cancellationToken),
                cancellationToken
            )
            .ConfigureAwait(false);
        FFmpegWorkerCodecCache.Invalidate();
        await LookAgainAsync().ConfigureAwait(false);
    }

    // Earlier versions kept the archive of a download that had failed.
    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        string downloads = Path.Combine(_homeDirectory, "tmp");
        if (Directory.Exists(downloads))
        {
            foreach (string archive in Directory.EnumerateFiles(downloads, "ffmpeg-n*-gpl-shared-*"))
                File.Delete(archive);
        }

        return Task.CompletedTask;
    }

    private async Task<string> PrepareBuildAsync(
        RuntimeComponentInstallContext context,
        Regex builds,
        CancellationToken cancellationToken
    )
    {
        FFmpegBuild build = await FFmpegBuilds
            .FindAsync(context.HttpClient, builds, cancellationToken)
            .ConfigureAwait(false);
        s_logger.LogInformation("Downloading {Build}", build.Name);
        string work = context.CreateWorkDirectory(_homeDirectory);
        string archive = Path.Combine(work, build.Name);
        await context.DownloadAsync(build.Download, archive, cancellationToken).ConfigureAwait(false);
        string unpacked = Path.Combine(work, "unpacked");
        await context.ExtractAsync(archive, unpacked, cancellationToken).ConfigureAwait(false);

        context.Report(RuntimeComponentInstallStage.Finishing);
        string prepared = Path.Combine(work, "ffmpeg");
        FFmpegBuilds.Arrange(unpacked, prepared);
        return prepared;
    }

    private async Task MoveIntoPlaceAsync(
        RuntimeComponentInstallContext context,
        string prepared,
        CancellationToken cancellationToken
    )
    {
        // Another Beutl can have installed it meanwhile, and be using it by now.
        if (!context.IsReinstall && Directory.Exists(_directory))
        {
            try
            {
                await VerifyAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (RuntimeComponentException ex)
            {
                s_logger.LogInformation(ex, "What is in {Directory} cannot be loaded, so it is replaced.", _directory);
            }
        }

        await context
            .MoveIntoPlaceAsync(prepared, _directory, () => VerifyAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    // Loads the libraries that are there now, while the shared workers are stopped.
    private async Task VerifyAsync(CancellationToken cancellationToken)
    {
        // Lets a worker start although the libraries were missing a moment ago, and tells nobody that they are there before it has.
        FFmpegLibraryState.MarkVerificationStarted();
        try
        {
            await _load(isShared: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new RuntimeComponentException(Strings.FFmpeg_verification_failed, ex);
        }
    }

    private static async Task<(string? Version, string? Directory)> LoadInWorkerAsync(
        bool isShared,
        CancellationToken cancellationToken
    )
    {
        if (isShared)
        {
            await FFmpegWorkerProcess.DecodingInstance.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
            return FFmpegWorkerProcess.DecodingInstance.Library;
        }

        using var worker = new FFmpegWorkerProcess();
        await worker.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        return worker.Library;
    }

    private async Task LookAgainAsync()
    {
        try
        {
            FFmpegLibraryState.MarkVerificationStarted();
            // A worker that starts says that it has loaded them, but not one that still runs, as after a download that failed.
            if (await FindInstalledAsync(CancellationToken.None).ConfigureAwait(false) is not null)
                FFmpegLibraryState.MarkInstalled();
        }
        catch (Exception ex)
        {
            FFmpegLibraryState.MarkMissing();
            s_logger.LogWarning(ex, "The FFmpeg worker could not be started.");
        }
    }

    private static bool IsIn(string directory, string parent)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return path.Equals(root, comparison) || path.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }

    // 8.1.4 of n8.1.4-45-gf8dfad3613.
    [GeneratedRegex(@"^n?(\d+(?:\.\d+)+)")]
    private static partial Regex LeadingVersion();
}
