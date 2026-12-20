using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Html;

/// <summary>The steps of an installation of CEF, for a progress display.</summary>
public enum CefInstallStage
{
    Preparing,
    Downloading,
    Verifying,
    Extracting,
    Finishing,
}

/// <param name="Stage">What is being done.</param>
/// <param name="BytesDone">How much of the download has arrived; zero outside <see cref="CefInstallStage.Downloading"/>.</param>
/// <param name="BytesTotal">The size of the download, which is known from the pinned build.</param>
public readonly record struct CefInstallProgress(CefInstallStage Stage, long BytesDone, long BytesTotal)
{
    /// <summary>A fraction between 0 and 1 while there is a size to measure by, otherwise null.</summary>
    public double? Fraction => Stage == CefInstallStage.Downloading && BytesTotal > 0 ? (double)BytesDone / BytesTotal : null;
}

public sealed class CefInstallException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Downloads the CEF build that <see cref="CefPin"/> names from the CEF project's build server, checks it against the
/// checksum the build index lists, and unpacks it below the Beutl home.
/// </summary>
/// <remarks>
/// <para>
/// The unpacked files go to <c>&lt;home&gt;/cef/&lt;version&gt;-&lt;platform&gt;</c> in one step, as the last thing that
/// happens, so an installation that was cancelled or failed leaves nothing there that looks complete. A second call with a
/// complete installation present downloads nothing, and two callers that finish together share the one that is there first.
/// </para>
/// <para>
/// Nothing downloads CEF on its own, and <see cref="HtmlPage"/> does not either: callers install it first. Both hosts do that without
/// asking, when a page first needs it, through <see cref="CefInstallService"/>, which makes the one download that every page shares.
/// </para>
/// </remarks>
public sealed class CefInstaller
{
    private static readonly ILogger s_logger = Log.CreateLogger<CefInstaller>();

    // How long a caller waits for another one that is moving its files in; that takes seconds at most.
    private static readonly TimeSpan s_lockTimeout = TimeSpan.FromMinutes(2);

    private readonly string _homeDirectory;
    private readonly CefDistribution _distribution;
    private readonly Func<HttpClient> _clientFactory;
    private readonly Func<string, string, CancellationToken, Task> _extract;

    public CefInstaller()
        : this(
            BeutlEnvironment.GetHomeDirectoryPath(),
            CefPin.CurrentDistribution ?? throw new PlatformNotSupportedException(
                "CEF is not offered for this operating system and processor."),
            static () => new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            ExtractWithTarAsync)
    {
    }

    internal CefInstaller(
        string homeDirectory,
        CefDistribution distribution,
        Func<HttpClient> clientFactory,
        Func<string, string, CancellationToken, Task> extract)
    {
        _homeDirectory = homeDirectory;
        _distribution = distribution;
        _clientFactory = clientFactory;
        _extract = extract;
    }

    /// <summary>Whether this operating system and processor is one CEF is offered for.</summary>
    public static bool IsSupported => CefPin.CurrentDistribution is not null;

    /// <summary>The size of the download in bytes.</summary>
    public long DownloadSize => _distribution.Size;

    /// <summary>The folder the pinned build is installed in, whether or not it is there yet.</summary>
    public string InstallDirectory => CefLayout.GetInstallDirectory(_homeDirectory, CefPin.Version, _distribution.Platform);

    /// <summary>Whether the folder holds a complete build of the pinned version, for this platform.</summary>
    public bool IsInstalled => CefLayout.IsComplete(InstallDirectory) && IsMarkedForThisBuild(InstallDirectory);

    /// <summary>The URL the build is downloaded from, for a message that says where it comes from.</summary>
    public string DownloadUrl => _distribution.Url;

    /// <summary>
    /// Installs the pinned CEF build if it is not installed.
    /// </summary>
    /// <returns>The folder the build is in.</returns>
    /// <exception cref="OperationCanceledException">The installation was cancelled; nothing is left behind.</exception>
    /// <exception cref="CefInstallException">The download, the checksum or the unpacking failed.</exception>
    public async Task<string> InstallAsync(IProgress<CefInstallProgress>? progress = null, CancellationToken ct = default)
    {
        string target = InstallDirectory;
        if (IsInstalled)
        {
            return target;
        }

        string parent = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(parent);
        string work = Path.Combine(parent, ".install-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            progress?.Report(new CefInstallProgress(CefInstallStage.Preparing, 0, _distribution.Size));
            string archive = Path.Combine(work, _distribution.FileName);
            await DownloadAsync(archive, progress, ct);
            ct.ThrowIfCancellationRequested();

            progress?.Report(new CefInstallProgress(CefInstallStage.Extracting, 0, _distribution.Size));
            string extracted = Path.Combine(work, "unpacked");
            Directory.CreateDirectory(extracted);
            try
            {
                await _extract(archive, extracted, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not CefInstallException)
            {
                throw new CefInstallException($"The CEF archive could not be unpacked: {ex.Message}", ex);
            }

            ct.ThrowIfCancellationRequested();
            File.Delete(archive);
            progress?.Report(new CefInstallProgress(CefInstallStage.Finishing, 0, _distribution.Size));
            string root = Path.Combine(work, "root");
            Arrange(extracted, root);
            File.WriteAllText(
                MarkerPath(root),
                JsonSerializer.Serialize(new { version = CefPin.Version, platform = _distribution.Platform, sha1 = _distribution.Sha1 }));
            if (!CefLayout.IsComplete(root))
            {
                throw new CefInstallException("The CEF archive does not hold the files the renderer needs.");
            }

            // Another caller may have finished while this one downloaded, and its installation may already be in use: a
            // worker holds the files it loaded, and on Windows they cannot be deleted under it. So what is checked and moved
            // here is checked and moved by one caller at a time, across processes.
            using (await AcquireFinalizationLockAsync(parent, ct))
            {
                if (IsInstalled)
                {
                    s_logger.LogInformation("CEF {Version} was installed in {Directory} by another caller meanwhile", CefPin.Version, target);
                    return target;
                }

                if (Directory.Exists(target))
                {
                    // Only a broken installation is replaced.
                    Directory.Delete(target, recursive: true);
                }

                Directory.Move(root, target);
            }

            s_logger.LogInformation("Installed CEF {Version} in {Directory}", CefPin.Version, target);
            return target;
        }
        finally
        {
            TryDelete(work);
        }
    }

    private static string MarkerPath(string root) => Path.Combine(root, "beutl-cef.json");

    // The marker says which build the folder holds. A folder that holds another one (copied from another machine, or left by
    // a build for the other processor) is not an installation of this one, whatever it is named.
    private bool IsMarkedForThisBuild(string root)
    {
        try
        {
            using JsonDocument marker = JsonDocument.Parse(File.ReadAllBytes(MarkerPath(root)));
            JsonElement element = marker.RootElement;
            return element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("platform", out JsonElement platform)
                && platform.ValueKind == JsonValueKind.String
                && platform.ValueEquals(_distribution.Platform)
                && element.TryGetProperty("sha1", out JsonElement sha1)
                && sha1.ValueKind == JsonValueKind.String
                && string.Equals(sha1.GetString(), _distribution.Sha1, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    // A file that the caller holds open without sharing it: the operating system gives it up when the process ends, however it
    // ends, so a caller that crashed cannot keep the others waiting. It is not deleted afterwards; deleting a lock that others
    // may be about to take would let two of them hold it.
    private static async Task<FileStream> AcquireFinalizationLockAsync(string directory, CancellationToken ct)
    {
        string path = Path.Combine(directory, ".install.lock");
        var waited = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (IOException) when (waited.Elapsed < s_lockTimeout)
            {
                // Held by another installation that is moving its files in.
                await Task.Delay(50, ct);
            }
            catch (IOException ex)
            {
                throw new CefInstallException("Another installation of CEF did not finish in time.", ex);
            }
        }
    }

    private async Task DownloadAsync(string archive, IProgress<CefInstallProgress>? progress, CancellationToken ct)
    {
        using HttpClient client = _clientFactory();
        try
        {
            using HttpResponseMessage response = await client.GetAsync(_distribution.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new CefInstallException($"The download of CEF failed with HTTP {(int)response.StatusCode} from {_distribution.Url}.");
            }

            long? length = response.Content.Headers.ContentLength;
            if (length is { } announced && announced != _distribution.Size)
            {
                // The pinned checksum belongs to another file; there is no point in downloading it.
                throw new CefInstallException(
                    $"The server announces {announced} bytes for {_distribution.FileName}, but {_distribution.Size} were expected.");
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            await using (Stream source = await response.Content.ReadAsStreamAsync(ct))
            await using (var destination = new FileStream(archive, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                byte[] buffer = new byte[1 << 20];
                long done = 0;
                long reportedAt = Stopwatch.GetTimestamp();
                progress?.Report(new CefInstallProgress(CefInstallStage.Downloading, 0, _distribution.Size));
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (Stopwatch.GetElapsedTime(reportedAt) > TimeSpan.FromMilliseconds(100))
                    {
                        reportedAt = Stopwatch.GetTimestamp();
                        progress?.Report(new CefInstallProgress(CefInstallStage.Downloading, done, _distribution.Size));
                    }
                }

                progress?.Report(new CefInstallProgress(CefInstallStage.Downloading, done, _distribution.Size));
            }

            progress?.Report(new CefInstallProgress(CefInstallStage.Verifying, _distribution.Size, _distribution.Size));
            string actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (!string.Equals(actual, _distribution.Sha1, StringComparison.OrdinalIgnoreCase))
            {
                throw new CefInstallException(
                    $"The checksum of the downloaded file is {actual}, not the {_distribution.Sha1} that the CEF build index lists. The file was discarded.");
            }
        }
        catch (HttpRequestException ex)
        {
            throw new CefInstallException($"CEF could not be downloaded from {_distribution.Url}: {ex.Message}", ex);
        }
        catch (IOException ex)
        {
            throw new CefInstallException($"CEF could not be stored: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Moves what the renderer needs from the unpacked archive into <paramref name="root"/>, in the shape
    /// <see cref="CefLayout"/> describes.
    /// </summary>
    private void Arrange(string extracted, string root)
    {
        string top = Directory.GetDirectories(extracted).FirstOrDefault()
            ?? throw new CefInstallException("The CEF archive is empty.");
        Directory.CreateDirectory(root);
        if (OperatingSystem.IsMacOS())
        {
            string app = Path.Combine(top, "Release", "cefclient.app");
            if (!Directory.Exists(app))
            {
                throw new CefInstallException("The CEF archive has no cefclient.app, which carries the framework and the helper apps.");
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

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not remove {Directory}", directory);
        }
    }

    /// <summary>Unpacks a <c>.tar.xz</c> with the system's <c>tar</c>, as the FFmpeg installation does.</summary>
    internal static async Task ExtractWithTarAsync(string archive, string destination, CancellationToken ct)
    {
        var info = new ProcessStartInfo("tar")
        {
            ArgumentList = { "-xJf", archive, "-C", destination },
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process process = Process.Start(info)
            ?? throw new CefInstallException("tar could not be started, which is needed to unpack the CEF archive.");
        Task<string> error = process.StandardError.ReadToEndAsync(ct);
        _ = process.StandardOutput.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            // Killing is asynchronous, and the caller deletes the folder tar writes to as soon as this returns; a file tar still
            // holds open cannot be deleted on Windows. The token is the one that was cancelled, so it is not passed on.
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
            }

            throw;
        }

        if (process.ExitCode != 0)
        {
            throw new CefInstallException($"tar could not unpack the CEF archive (exit code {process.ExitCode}): {await error}");
        }
    }
}
