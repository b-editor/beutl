using System.Text.Json;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Html;

/// <summary>
/// The browser that draws HTML pages: the CEF build that <see cref="CefPin"/> names, downloaded from the CEF project's build server,
/// checked against the checksum the build index lists, and unpacked below the Beutl home.
/// </summary>
/// <remarks>
/// The unpacked files go to <c>&lt;home&gt;/cef/&lt;version&gt;-&lt;platform&gt;</c> in one step, as the last thing that happens, so an
/// installation that was canceled or failed leaves nothing there that looks complete, and two callers that finish together share the one
/// that is there first. The folder of another version stays for as long as another version of Beutl uses it.
/// </remarks>
public sealed class CefComponent : RuntimeComponent
{
    // In every installed build. It says which one the folder holds, and its date when it was last used.
    internal const string MarkerName = "beutl-cef.json";
    internal const string ComponentId = "cef";

    private static readonly ILogger s_logger = Log.CreateLogger<CefComponent>();

    private readonly string _homeDirectory;
    private readonly CefDistribution? _distribution;

    // Runs an action while no worker runs from the installed files.
    private readonly Func<Func<Task>, CancellationToken, Task> _whileStopped;

    public CefComponent()
        : this(BeutlEnvironment.GetHomeDirectoryPath(), CefPin.CurrentDistribution, static (action, token) =>
            HtmlWorkerProcess.Shared.WhileStoppedAsync(action, token)
        ) { }

    internal CefComponent(
        string homeDirectory,
        CefDistribution? distribution,
        Func<Func<Task>, CancellationToken, Task>? whileStopped = null
    )
    {
        _homeDirectory = homeDirectory;
        _distribution = distribution;
        _whileStopped = whileStopped ?? (static (action, _) => action());
    }

    public override string Id => ComponentId;

    public override string DisplayName => ComponentStrings.Cef;

    internal override string Purpose => ComponentStrings.Cef_Purpose;

    internal override string IconName => "Code";

    public override RuntimeComponentRefresh Refresh => RuntimeComponentRefresh.Frames;

    // What people know as the version of CEF; the pin also has the revisions of CEF and Chromium.
    internal static string Version => CefPin.Version.Split('+')[0];

    private string CefDirectory => Path.Combine(_homeDirectory, "cef");

    /// <summary>The folder the pinned build is installed in, whether or not it is there yet.</summary>
    internal string InstallDirectory =>
        CefLayout.GetInstallDirectory(
            _homeDirectory,
            CefPin.Version,
            (_distribution ?? throw new PlatformNotSupportedException("CEF is not offered here.")).Platform
        );

    /// <summary>Whether the folder holds a complete build of the pinned version, for this platform.</summary>
    internal bool IsInstalled =>
        _distribution is not null && CefLayout.IsComplete(InstallDirectory) && IsMarkedForThisBuild(InstallDirectory);

    private static string? OverriddenDirectory =>
        Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable) is { Length: > 0 } directory
            ? directory
            : null;

    public override RuntimeComponentFailure? FindObstacle()
    {
        if (OverriddenDirectory is { } directory && !CefLayout.IsComplete(directory))
        {
            return new RuntimeComponentFailure(
                RuntimeComponentFailureKind.Unsupported,
                $"{CefInstallation.OverrideVariable} is set, but the folder it names is not a complete CEF."
            );
        }

        return _distribution is null
            ? new RuntimeComponentFailure(
                RuntimeComponentFailureKind.Unsupported,
                "CEF, which draws HTML pages, is not offered for this operating system and processor."
            )
            : null;
    }

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken) =>
        Task.FromResult(
            OverriddenDirectory is { } directory
                ? CefLayout.IsComplete(directory)
                    ? new RuntimeComponentInfo(null, directory, RuntimeComponentOrigin.External) { CanInstall = false }
                    : null
                : IsInstalled
                    ? new RuntimeComponentInfo(Version, InstallDirectory)
                    : null
        );

    public override Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed,
        HttpClient httpClient,
        CancellationToken cancellationToken
    )
        // Beutl runs on the pinned build only, so there is no newer one to offer.
        =>
        Task.FromResult(_distribution is null ? null : new RuntimeComponentRelease(Version, _distribution.Size));

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        CefDistribution distribution = _distribution
            ?? throw new PlatformNotSupportedException("CEF is not offered here.");
        string work = context.CreateWorkDirectory(CefDirectory);
        string archive = Path.Combine(work, distribution.FileName);
        await context.DownloadAsync(distribution.ToDownload(), archive, cancellationToken).ConfigureAwait(false);
        string extracted = Path.Combine(work, "unpacked");
        await context.ExtractAsync(archive, extracted, cancellationToken).ConfigureAwait(false);
        File.Delete(archive);

        context.Report(RuntimeComponentInstallStage.Finishing);
        string root = Path.Combine(work, "root");
        Arrange(extracted, root);
        await File.WriteAllTextAsync(
                Path.Combine(root, MarkerName),
                JsonSerializer.Serialize(
                    new
                    {
                        version = CefPin.Version,
                        platform = distribution.Platform,
                        sha1 = distribution.Sha1,
                    }
                ),
                cancellationToken
            )
            .ConfigureAwait(false);
        if (!CefLayout.IsComplete(root))
        {
            throw new RuntimeComponentException("The CEF archive does not hold the files the renderer needs.")
            {
                Kind = RuntimeComponentFailureKind.Damaged,
            };
        }

        // Another caller may have finished while this one downloaded, and a worker may be running from its files by then.
        await _whileStopped(
                () =>
                    context.MoveIntoPlaceAsync(
                        root,
                        InstallDirectory,
                        () => !context.IsReinstall && IsInstalled,
                        verify: null,
                        cancellationToken
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
        RuntimeComponentFiles.DeleteUnusedVersions(CefDirectory, InstallDirectory, MarkerName, s_logger);
    }

    // With the versions that other versions of Beutl use: the user does not want any of it.
    public override Task UninstallAsync(CancellationToken cancellationToken) =>
        _whileStopped(
            () => RuntimeComponentFiles.DeleteDirectoryAsync(CefDirectory, cancellationToken),
            cancellationToken
        );

    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        if (_distribution is not null)
            RuntimeComponentFiles.DeleteUnusedVersions(CefDirectory, InstallDirectory, MarkerName, s_logger);
        return Task.CompletedTask;
    }

    // The marker says which build the folder holds. A folder that holds another one (copied from another machine, or left by a build for
    // the other processor) is not an installation of this one, whatever it is named.
    private bool IsMarkedForThisBuild(string root)
    {
        try
        {
            using JsonDocument marker = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, MarkerName)));
            JsonElement element = marker.RootElement;
            return element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("platform", out JsonElement platform)
                && platform.ValueKind == JsonValueKind.String
                && platform.ValueEquals(_distribution!.Platform)
                && element.TryGetProperty("sha1", out JsonElement sha1)
                && sha1.ValueKind == JsonValueKind.String
                && string.Equals(sha1.GetString(), _distribution.Sha1, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Moves what the renderer needs from the unpacked archive into <paramref name="root"/>, in the shape
    /// <see cref="CefLayout"/> describes.
    /// </summary>
    private static void Arrange(string extracted, string root)
    {
        string top = Directory.GetDirectories(extracted).FirstOrDefault()
            ?? throw new RuntimeComponentException("The CEF archive is empty.")
            {
                Kind = RuntimeComponentFailureKind.Damaged,
            };
        Directory.CreateDirectory(root);
        if (OperatingSystem.IsMacOS())
        {
            string app = Path.Combine(top, "Release", "cefclient.app");
            if (!Directory.Exists(app))
            {
                throw new RuntimeComponentException(
                    "The CEF archive has no cefclient.app, which carries the framework and the helper apps."
                )
                {
                    Kind = RuntimeComponentFailureKind.Damaged,
                };
            }

            Directory.Move(app, Path.Combine(root, "cefclient.app"));
        }
        else
        {
            string release = Path.Combine(root, "Release");
            MoveIfPresent(Path.Combine(top, "Release"), release);
            MoveContentsIfPresent(Path.Combine(top, "Resources"), release);
        }

        foreach (string name in new[] { "LICENSE.txt", "CREDITS.html" })
        {
            string file = Path.Combine(top, name);
            if (File.Exists(file))
            {
                File.Move(file, Path.Combine(root, name));
            }
        }
    }

    private static void MoveIfPresent(string source, string destination)
    {
        if (Directory.Exists(source))
        {
            Directory.Move(source, destination);
        }
    }

    // The resource files go beside the library, where CEF looks for them (see CefLayout.ResourcesDirectory).
    private static void MoveContentsIfPresent(string source, string destination)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
        {
            File.Move(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (string directory in Directory.GetDirectories(source))
        {
            Directory.Move(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}
