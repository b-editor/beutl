using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Beutl.Extensions.FFmpeg.Properties;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg;

// Version is that of the FFmpeg in it, as far as its name tells it.
internal sealed record FFmpegBuild(string Name, string? Version, RuntimeComponentDownload Download);

// The builds of FFmpeg for Windows and Linux at https://github.com/FFmpeg-Builds/FFmpeg-Builds.
internal static partial class FFmpegBuilds
{
    // The newest build is there twice: in a release of its own, whose files are named with the version, and in the one called "latest".
    internal const string ReleasesUrl = "https://api.github.com/repos/FFmpeg-Builds/FFmpeg-Builds/releases?per_page=2";

    // The last build of every month stays for two years. New builds are only made of the latest versions, so this Beutl can need one of them.
    internal const string OldReleasesUrl =
        "https://api.github.com/repos/FFmpeg-Builds/FFmpeg-Builds/releases?per_page=100";
    internal const string LatestPageUrl =
        "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/expanded_assets/latest";
    internal const string LatestDownloadUrl =
        "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/";
    private const string ChecksumsName = "checksums.sha256";

    private static readonly ILogger s_logger = Log.CreateLogger(typeof(FFmpegBuilds));

    // What the files for this machine are named. Null where there are none.
    public static Regex? CurrentPattern { get; } =
        (OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), RuntimeInformation.OSArchitecture) switch
        {
            (true, _, Architecture.X64) => new(@"^ffmpeg-n8[0-9.-]+-.*-win64-gpl-shared-8[0-9.-]+\.zip$"),
            (true, _, Architecture.Arm64) => new(@"^ffmpeg-n8[0-9.-]+-.*-winarm64-gpl-shared-8[0-9.-]+\.zip$"),
            (_, true, Architecture.X64) => new(@"^ffmpeg-n8[0-9.-]+-.*-linux64-gpl-shared-8[0-9.-]+\.tar\.xz$"),
            (_, true, Architecture.Arm64) => new(@"^ffmpeg-n8[0-9.-]+-.*-linuxarm64-gpl-shared-8[0-9.-]+\.tar\.xz$"),
            _ => null,
        };

    public static async Task<FFmpegBuild> FindAsync(
        HttpClient client,
        Regex pattern,
        CancellationToken cancellationToken
    ) =>
        await TryFindAsync(client, ReleasesUrl, pattern, cancellationToken).ConfigureAwait(false)
        ?? await TryFindAsync(client, OldReleasesUrl, pattern, cancellationToken).ConfigureAwait(false)
        ?? throw new RuntimeComponentException(Strings.Failed_to_find_FFmpeg_release);

    private static async Task<FFmpegBuild?> TryFindAsync(
        HttpClient client,
        string releasesUrl,
        Regex pattern,
        CancellationToken cancellationToken
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, releasesUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            s_logger.LogWarning("The GitHub API answered {StatusCode}: {Body}", (int)response.StatusCode, body);
            // The API answers only so many requests of an address without an account, and several people can share one. The page of the
            // release lists the same files.
            return await TryFindOnPageAsync(client, pattern, cancellationToken).ConfigureAwait(false)
                ?? throw (
                    IsRateLimited(response, body)
                        ? new RuntimeComponentException(
                            GetRateLimitEnd(response) is { } end
                                ? string.Format(
                                    Strings.Failed_to_find_FFmpeg_release_rate_limited,
                                    end.ToLocalTime().ToString("t")
                                )
                                : Strings.Failed_to_find_FFmpeg_release_rate_limited_unknown
                        )
                        : new RuntimeComponentException($"The GitHub API answered HTTP {(int)response.StatusCode}.")
                        {
                            Kind = RuntimeComponentFailureKind.ServerError,
                            Host = new Uri(releasesUrl).Host,
                            StatusCode = response.StatusCode,
                        }
                );
        }

        response.EnsureSuccessStatusCode();
        GitHubRelease[] releases = await response
            .Content.ReadFromJsonAsync<GitHubRelease[]>(cancellationToken)
            .ConfigureAwait(false)
            ?? [];
        return releases
            .SelectMany(release => release.Assets ?? [])
            .Where(asset => asset is { Name: not null, BrowserDownloadUrl: not null } && pattern.IsMatch(asset.Name))
            .Select(asset => new FFmpegBuild(asset.Name!, GetVersion(asset.Name!), CreateDownload(asset)))
            .MaxBy(build => Version.TryParse(build.Version, out Version? version) ? version : null);
    }

    // Moves the program and the libraries, which an archive has in folders of their own below one named after the build, into one folder.
    public static void Arrange(string unpacked, string directory)
    {
        Directory.CreateDirectory(directory);
        string[] folders =
        [
            .. Directory
                .GetDirectories(unpacked)
                .SelectMany(build => new[] { Path.Combine(build, "bin"), Path.Combine(build, "lib") }),
        ];
        foreach (string file in folders.Where(Directory.Exists).SelectMany(Directory.GetFiles))
            File.Move(file, Path.Combine(directory, Path.GetFileName(file)), overwrite: true);
        if (!Directory.EnumerateFiles(directory).Any())
            throw new RuntimeComponentException("The archive has no FFmpeg.")
            {
                Kind = RuntimeComponentFailureKind.Damaged,
            };
    }

    private static RuntimeComponentDownload CreateDownload(GitHubAsset asset)
    {
        const string algorithm = "sha256:";
        RuntimeComponentChecksum? checksum =
            asset.Digest is { } digest && digest.StartsWith(algorithm, StringComparison.Ordinal)
                ? RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, digest[algorithm.Length..])
                : null;
        return new RuntimeComponentDownload(asset.BrowserDownloadUrl!)
        {
            Size = asset.Size,
            Checksum = checksum,
            // GitHub's download pages can fail while its API still serves the same file (#4179).
            Fallback = asset.Url is null
                ? null
                : new RuntimeComponentDownload(asset.Url)
                {
                    Size = asset.Size,
                    Checksum = checksum,
                    Accept = "application/octet-stream",
                },
        };
    }

    private static async Task<FFmpegBuild?> TryFindOnPageAsync(
        HttpClient client,
        Regex pattern,
        CancellationToken cancellationToken
    )
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestPageUrl);
            request.Headers.Accept.ParseAdd("text/html");
            using HttpResponseMessage response = await client
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            string page = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            string? name = AssetLink()
                .Matches(page)
                .Select(match => WebUtility.HtmlDecode(match.Groups["name"].Value))
                .FirstOrDefault(pattern.IsMatch);
            if (name is null)
                return null;
            string checksums = await client
                .GetStringAsync(LatestDownloadUrl + ChecksumsName, cancellationToken)
                .ConfigureAwait(false);
            return new FFmpegBuild(
                name,
                GetVersion(name),
                new RuntimeComponentDownload(LatestDownloadUrl + name)
                {
                    Checksum = checksums
                        .Split('\n')
                        .Select(line =>
                            line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        )
                        .FirstOrDefault(parts => parts is [_, var file] && file.TrimStart('*') == name)
                        is [var hash, _]
                        ? RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, hash)
                        : null,
                }
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            s_logger.LogWarning(ex, "Could not read the page of the FFmpeg release.");
            return null;
        }
    }

    private static string? GetVersion(string name) =>
        VersionInName().Match(name) is { Success: true } match ? match.Groups[1].Value : null;

    private static bool IsRateLimited(HttpResponseMessage response, string body)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests || response.Headers.RetryAfter != null)
            return true;
        if (
            response.Headers.TryGetValues("x-ratelimit-remaining", out IEnumerable<string>? remaining)
            && remaining.FirstOrDefault() == "0"
        )
            return true;

        // Primary and secondary limits both name themselves in the body; the rate-limited
        // responses seen in the wild also use it as the reason phrase.
        return response.ReasonPhrase?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) == true
            || body.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private static DateTimeOffset? GetRateLimitEnd(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
                return DateTimeOffset.UtcNow + delta;
            if (retryAfter.Date is { } date)
                return date;
        }

        return
            response.Headers.TryGetValues("x-ratelimit-reset", out IEnumerable<string>? values)
            && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out long seconds)
            && seconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
    }

    [GeneratedRegex(@"/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/(?<name>[^""'?#<>]+)")]
    private static partial Regex AssetLink();

    // 8.1.4 of ffmpeg-n8.1.4-45-gf8dfad3613-win64-gpl-shared-8.1.zip, and 8.1 of ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip.
    [GeneratedRegex(@"^ffmpeg-n(\d+(?:\.\d+)+)-")]
    private static partial Regex VersionInName();

    private sealed class GitHubRelease
    {
        [JsonPropertyName("assets")]
        public GitHubAsset[]? Assets { get; set; }
    }

    private sealed class GitHubAsset
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("size")]
        public long? Size { get; set; }

        // The checksum: "sha256:" and the hash in hexadecimal digits.
        [JsonPropertyName("digest")]
        public string? Digest { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }

        // The asset's API endpoint, which serves the file itself when asked for application/octet-stream.
        [JsonPropertyName("url")]
        public string? Url { get; set; }
    }
}
