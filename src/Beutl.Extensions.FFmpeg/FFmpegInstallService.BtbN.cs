using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Beutl.Extensions.FFmpeg.Properties;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg;

internal sealed class GitHubRateLimitException(DateTimeOffset? resetAt)
    : Exception("The GitHub API rate limit was exceeded.")
{
    // Null when GitHub sent no usable reset information.
    public DateTimeOffset? ResetAt { get; } = resetAt;
}

public partial class FFmpegInstallService
{
    private const string GitHubLatestAssetsPageUrl =
        "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/expanded_assets/latest";

    private const string GitHubLatestDownloadUrlPrefix =
        "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/";

    // The release page lists each asset as a link to .../releases/download/latest/<name>.
    private static readonly Regex s_assetLinkRegex = new(
        @"/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/(?<name>[^""'?#<>]+)",
        RegexOptions.Compiled);

    private static Regex? GetAssetNameRegex()
    {
        if (OperatingSystem.IsWindows())
        {
            return RuntimeInformation.OSArchitecture switch
            {
                Architecture.X64 => new(@"^ffmpeg-n8[0-9.-]+-.*-win64-gpl-shared-8[0-9.-]+\.zip$"),
                Architecture.Arm64 => new(@"^ffmpeg-n8[0-9.-]+-.*-winarm64-gpl-shared-8[0-9.-]+\.zip$"),
                _ => null
            };
        }
        else if (OperatingSystem.IsLinux())
        {
            return RuntimeInformation.OSArchitecture switch
            {
                Architecture.X64 => new(@"^ffmpeg-n8[0-9.-]+-.*-linux64-gpl-shared-8[0-9.-]+\.tar\.xz$"),
                Architecture.Arm64 => new(@"^ffmpeg-n8[0-9.-]+-.*-linuxarm64-gpl-shared-8[0-9.-]+\.tar\.xz$"),
                _ => null
            };
        }

        return null;
    }

    private readonly record struct AssetLookupResult(GitHubAsset? Asset, bool AlreadyLogged, string? ErrorDetail = null);

    private async Task<GitHubAsset?> FindAssetAsync(HttpClient client, CancellationToken ct = default)
        => (await FindAssetCoreAsync(client, GetAssetNameRegex(), ct)).Asset;

    private async Task<AssetLookupResult> FindAssetCoreAsync(
        HttpClient client, Regex? regex, CancellationToken ct = default)
    {
        if (regex == null)
            return new(null, AlreadyLogged: false);

        try
        {
            _logger.LogInformation("Fetching releases from GitHub API");
            using var request = new HttpRequestMessage(HttpMethod.Get, GitHubReleasesApiUrl);
            request.Headers.UserAgent.ParseAdd("Beutl");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");

            using HttpResponseMessage response = await client.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                string body = await response.Content.ReadAsStringAsync(ct);
                if (!IsRateLimited(response, body))
                {
                    // A 403 can also mean blocked access. The release page may still answer, but
                    // do not send the user to wait for a quota reset that is not coming.
                    _logger.LogWarning("GitHub API answered {StatusCode}: {Body}", (int)response.StatusCode, body);
                    return new(await TryFindAssetFromReleasePageAsync(client, regex, ct), AlreadyLogged: true);
                }

                throw new GitHubRateLimitException(GetRateLimitResetAt(response));
            }

            response.EnsureSuccessStatusCode();

            GitHubRelease[]? releases = await response.Content.ReadFromJsonAsync<GitHubRelease[]>(ct);
            if (releases == null)
                return new(null, AlreadyLogged: false);

            foreach (GitHubRelease release in releases)
            {
                if (release.Assets == null)
                    continue;

                foreach (GitHubAsset asset in release.Assets)
                {
                    if (asset.Name != null && regex.IsMatch(asset.Name))
                    {
                        _logger.LogInformation("Found FFmpeg asset: {Name}, URL: {Url}", asset.Name,
                            asset.BrowserDownloadUrl);
                        return new(asset, AlreadyLogged: false);
                    }
                }
            }

            _logger.LogWarning("No matching FFmpeg n8.0 asset found in releases");
            return new(null, AlreadyLogged: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (GitHubRateLimitException ex)
        {
            // Unauthenticated API requests are limited per IP, so a shared address can exhaust the
            // quota. The release page lists the same assets without using it.
            _logger.LogWarning(ex, "GitHub API rate limit reached, reading the release page instead");

            GitHubAsset? asset = await TryFindAssetFromReleasePageAsync(client, regex, ct);
            if (asset != null)
                return new(asset, AlreadyLogged: false);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Failed to fetch releases from GitHub API");
            return new(null, AlreadyLogged: true, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch releases from GitHub API");
            return new(null, AlreadyLogged: true, ex.Message);
        }
    }

    private async Task<GitHubAsset?> TryFindAssetFromReleasePageAsync(
        HttpClient client, Regex regex, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, GitHubLatestAssetsPageUrl);
            request.Headers.UserAgent.ParseAdd("Beutl");
            request.Headers.Accept.ParseAdd("text/html");

            using HttpResponseMessage response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            string html = await response.Content.ReadAsStringAsync(ct);

            foreach (Match match in s_assetLinkRegex.Matches(html))
            {
                string name = WebUtility.HtmlDecode(match.Groups["name"].Value);
                if (!regex.IsMatch(name))
                    continue;

                _logger.LogInformation("Found FFmpeg asset on the release page: {Name}", name);
                return new GitHubAsset
                {
                    Name = name,
                    BrowserDownloadUrl = GitHubLatestDownloadUrlPrefix + name,
                };
            }

            _logger.LogWarning("No matching FFmpeg asset found on the release page");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read the release page");
            return null;
        }
    }

    private static bool IsRateLimited(HttpResponseMessage response, string body)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return true;

        if (response.Headers.RetryAfter != null)
            return true;

        if (response.Headers.TryGetValues("x-ratelimit-remaining", out IEnumerable<string>? remaining)
            && remaining.FirstOrDefault() == "0")
        {
            return true;
        }

        // Primary and secondary limits both name themselves in the body; the rate-limited
        // responses seen in the wild also use it as the reason phrase.
        return response.ReasonPhrase?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) == true
            || body.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private static DateTimeOffset? GetRateLimitResetAt(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
                return DateTimeOffset.UtcNow + delta;
            if (retryAfter.Date is { } date)
                return date;
        }

        if (response.Headers.TryGetValues("x-ratelimit-reset", out IEnumerable<string>? values)
            && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out long seconds)
            && seconds > 0)
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        return null;
    }

    internal Task InstallFromBtbNBuildsAsync(HttpClient client, Regex? assetNameRegex = null)
        => InstallFromBtbNBuildsCoreAsync(client, assetNameRegex ?? GetAssetNameRegex());

    private async Task InstallFromBtbNBuildsCoreAsync(HttpClient client, Regex? assetNameRegex)
    {
        CancellationToken ct = _cts.Token;

        // 1. Resolve the download URL (GitHub API, or the release page when the API is rate limited)
        ProgressTextChanged?.Invoke(Strings.Fetching_release_information);
        IndeterminateChanged?.Invoke(true);

        AssetLookupResult lookup;
        try
        {
            lookup = await FindAssetCoreAsync(client, assetNameRegex, ct);
        }
        catch (GitHubRateLimitException ex)
        {
            _logger.LogWarning(ex, "Failed to get download URL for FFmpeg because the GitHub API is rate limited");
            ProgressTextChanged?.Invoke(ex.ResetAt is { } resetAt
                ? string.Format(Strings.Failed_to_find_FFmpeg_release_rate_limited, resetAt.ToLocalTime().ToString("t"))
                : Strings.Failed_to_find_FFmpeg_release_rate_limited_unknown);
            Completed?.Invoke(false);
            return;
        }

        GitHubAsset? asset = lookup.Asset;
        if (asset?.BrowserDownloadUrl == null)
        {
            if (!lookup.AlreadyLogged)
                _logger.LogWarning("Failed to get download URL for FFmpeg");
            ProgressTextChanged?.Invoke(lookup.ErrorDetail is { Length: > 0 }
                ? $"{Strings.Failed_to_find_FFmpeg_release} ({lookup.ErrorDetail})"
                : Strings.Failed_to_find_FFmpeg_release);
            Completed?.Invoke(false);
            return;
        }

        // 2. Download
        string? downloadedFile = await DownloadFileAsync(client, asset, ct);
        if (downloadedFile == null)
        {
            Completed?.Invoke(false);
            return;
        }

        // 3. Extract
        string installPath = GetFFmpegInstallPath();
        bool extracted = await ExtractArchiveAsync(downloadedFile, installPath, ct);
        if (!extracted)
        {
            Completed?.Invoke(false);
            return;
        }

        // 4. Clean up downloaded file
        try
        {
            File.Delete(downloadedFile);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete downloaded file: {File}", downloadedFile);
        }

        // 5. Verify FFmpeg installation
        await VerifyAndCompleteAsync();
    }

    private async Task<string?> DownloadFileAsync(HttpClient client, GitHubAsset asset, CancellationToken ct)
    {
        try
        {
            ProgressTextChanged?.Invoke(Language.MessageStrings.Downloading);

            string tempDir = Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "tmp");
            Directory.CreateDirectory(tempDir);
            // Named after the asset, as the API's URL ends in its id rather than its name.
            string filePath = Path.Combine(tempDir, Path.GetFileName(asset.Name!));

            _logger.LogInformation("Downloading FFmpeg from {Url}", asset.BrowserDownloadUrl);
            try
            {
                await DownloadToFileAsync(client, new HttpRequestMessage(HttpMethod.Get, asset.BrowserDownloadUrl), filePath, ct);
            }
            catch (Exception ex) when (asset.Url != null && !ct.IsCancellationRequested)
            {
                // GitHub's download pages can fail while its API still serves the same file (#4179).
                _logger.LogWarning(ex, "FFmpeg download failed, retrying through the GitHub API from {Url}", asset.Url);
                var request = new HttpRequestMessage(HttpMethod.Get, asset.Url);
                request.Headers.Accept.ParseAdd("application/octet-stream");
                request.Headers.UserAgent.ParseAdd("Beutl");
                await DownloadToFileAsync(client, request, filePath, ct);
            }

            ProgressTextChanged?.Invoke(Language.MessageStrings.DownloadComplete);
            IndeterminateChanged?.Invoke(false);
            _logger.LogInformation("Downloaded FFmpeg to {FilePath}", filePath);

            return filePath;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Failed to download FFmpeg");
            ProgressTextChanged?.Invoke(ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to download FFmpeg");
            ProgressTextChanged?.Invoke(ex.Message);
            return null;
        }
    }

    private async Task DownloadToFileAsync(HttpClient client, HttpRequestMessage request, string filePath, CancellationToken ct)
    {
        using (request)
        {
            ProgressChanged?.Invoke(0, 1);
            IndeterminateChanged?.Invoke(false);

            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            long? contentLength = response.Content.Headers.ContentLength;
            await using FileStream destination = File.Create(filePath);
            await using Stream download = await response.Content.ReadAsStreamAsync(ct);

            if (!contentLength.HasValue)
            {
                IndeterminateChanged?.Invoke(true);
                await download.CopyToAsync(destination, ct);
            }
            else
            {
                const int bufferSize = 81920;
                byte[] buffer = new byte[bufferSize];
                long totalBytesRead = 0;
                int bytesRead;
                while ((bytesRead = await download.ReadAsync(buffer, ct)) != 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                    totalBytesRead += bytesRead;
                    ProgressChanged?.Invoke(totalBytesRead, contentLength.Value);
                }
            }
        }
    }

    private async Task<bool> ExtractArchiveAsync(string archivePath, string destinationPath, CancellationToken ct)
    {
        try
        {
            ProgressTextChanged?.Invoke(Language.MessageStrings.Extracting);
            IndeterminateChanged?.Invoke(true);

            _logger.LogInformation("Extracting {Archive} to {Destination}", archivePath, destinationPath);

            // Clean up existing directory
            if (Directory.Exists(destinationPath))
            {
                Directory.Delete(destinationPath, true);
            }

            Directory.CreateDirectory(destinationPath);

            if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                await ExtractZipAsync(archivePath, destinationPath, ct);
            }
            else if (archivePath.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
            {
                await ExtractTarXzAsync(archivePath, destinationPath, ct);
            }
            else
            {
                throw new NotSupportedException($"Unsupported archive format: {archivePath}");
            }

            // Move files from inner directory (e.g., ffmpeg-n8.0-20241125-win64-gpl-shared/bin) to destination
            MoveExtractedFiles(destinationPath, ct);

            ProgressTextChanged?.Invoke(Language.MessageStrings.ExtractionComplete);
            IndeterminateChanged?.Invoke(false);
            _logger.LogInformation("Extraction complete");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to extract archive");
            ProgressTextChanged?.Invoke(ex.Message);
            return false;
        }
    }

    private async Task ExtractZipAsync(string zipPath, string destinationPath, CancellationToken ct)
    {
        await using ZipArchive archive = await ZipFile.OpenReadAsync(zipPath, ct);
        int total = archive.Entries.Count;
        int current = 0;

        // Compare against the destination plus a separator: a bare prefix would also accept a sibling such as
        // "ffmpeg-evil" next to "ffmpeg".
        string destinationRoot = Path.GetFullPath(destinationPath);
        string destinationPrefix = Path.EndsInDirectorySeparator(destinationRoot)
            ? destinationRoot
            : destinationRoot + Path.DirectorySeparatorChar;

        IndeterminateChanged?.Invoke(false);
        ProgressChanged?.Invoke(0, total);

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (entry.Length != 0)
            {
                string entryPath = Path.GetFullPath(Path.Combine(destinationRoot, entry.FullName));
                if (!entryPath.StartsWith(destinationPrefix, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Entry is outside of the target directory.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(entryPath)!);
                await using FileStream fs = File.Create(entryPath);
                await using Stream es = await entry.OpenAsync(ct);
                await es.CopyToAsync(fs, ct);
            }

            current++;
            ProgressChanged?.Invoke(current, total);
        }
    }

    private static async Task ExtractTarXzAsync(string tarXzPath, string destinationPath, CancellationToken ct)
    {
        // Use tar command on Linux
        ProcessStartInfo psi = new("tar")
        {
            ArgumentList = { "-xJf", tarXzPath, "-C", destinationPath },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using Process? process = Process.Start(psi);
        if (process == null)
        {
            throw new InvalidOperationException("Failed to start tar process");
        }

        await process.WaitForExitAsync(ct);

        if (process.ExitCode != 0)
        {
            string error = await process.StandardError.ReadToEndAsync(ct);
            throw new InvalidOperationException($"tar extraction failed: {error}");
        }
    }

    private static void MoveExtractedFiles(string destinationPath, CancellationToken ct)
    {
        // BtbN builds extract to a subdirectory like "ffmpeg-n8.0-20241125-win64-gpl-shared"
        // We need to find the bin directory and move its contents
        string[] directories = Directory.GetDirectories(destinationPath);
        if (directories.Length == 1)
        {
            string extractedDir = directories[0];
            string binDir = Path.Combine(extractedDir, "bin");

            if (Directory.Exists(binDir))
            {
                // Move all files from bin to destination
                MoveFiles(binDir, destinationPath, ct);

                // Also copy library files if they exist separately (for shared builds)
                string libDir = Path.Combine(extractedDir, "lib");
                if (Directory.Exists(libDir))
                {
                    MoveFiles(libDir, destinationPath, ct);
                }

                // Delete the extracted subdirectory
                Directory.Delete(extractedDir, true);
            }
        }
    }

    private static void MoveFiles(string sourceDir, string destinationPath, CancellationToken ct)
    {
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            string destFile = Path.Combine(destinationPath, Path.GetFileName(file));
            File.Move(file, destFile, true);
        }
    }
}
