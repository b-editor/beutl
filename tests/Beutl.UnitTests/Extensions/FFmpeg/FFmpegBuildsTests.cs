using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Beutl.Extensions.FFmpeg;
using Beutl.RuntimeComponents;
using Beutl.UnitTests.Core.RuntimeComponents;
using FFmpegStrings = Beutl.Extensions.FFmpeg.Properties.Strings;

namespace Beutl.UnitTests.Extensions.FFmpeg;

[TestFixture]
public sealed class FFmpegBuildsTests
{
    private const string LatestName = "ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip";
    private const string VersionedName = "ffmpeg-n8.1.4-45-gf8dfad3613-win64-gpl-shared-8.1.zip";
    private const string AssetUrl = "https://api.github.com/repos/FFmpeg-Builds/FFmpeg-Builds/releases/assets/1";
    private static readonly string s_sha256 = Convert.ToHexStringLower(SHA256.HashData("a build"u8));
    private static readonly Regex s_pattern = new(@"^ffmpeg-n8[0-9.-]+-.*-win64-gpl-shared-8[0-9.-]+\.zip$");

    [Test]
    public async Task The_build_whose_name_tells_the_version_is_found_with_its_size_and_checksum()
    {
        var server = new FakeServer(_ =>
            Text(Releases(LatestName, "ffmpeg-n7.1-latest-win64-gpl-shared-7.1.zip", VersionedName))
        );

        FFmpegBuild build = await FindAsync(server);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((build.Name, build.Version), Is.EqualTo((VersionedName, "8.1.4")));
            Assert.That(build.Download.Url, Is.EqualTo(PageUrl(VersionedName)));
            Assert.That(build.Download.Size, Is.EqualTo(7));
            Assert.That(build.Download.Checksum?.ToString(), Is.EqualTo($"SHA256 {s_sha256}"));
            // GitHub's download pages answered 504 for every asset of this repository while its API served the same files.
            Assert.That(
                (build.Download.Fallback?.Url, build.Download.Fallback?.Accept),
                Is.EqualTo((AssetUrl, "application/octet-stream"))
            );
            Assert.That(build.Download.Fallback?.Checksum, Is.EqualTo(build.Download.Checksum));
            Assert.That(server.Requests, Is.EqualTo(new[] { FFmpegBuilds.ReleasesUrl }));
        }
    }

    // As for a Beutl that has got old: new builds are made of the latest versions only.
    [Test]
    public async Task An_old_build_is_found_when_new_ones_are_of_later_versions()
    {
        const string later = "ffmpeg-n10.0-latest-win64-gpl-shared-10.0.zip";
        var server = new FakeServer(request =>
            Text(
                request.RequestUri!.AbsoluteUri == FFmpegBuilds.ReleasesUrl
                    ? Releases(later, later)
                    : Releases(later, later, VersionedName, "ffmpeg-n8.1.3-9-g29e619e767-win64-gpl-shared-8.1.zip")
            )
        );

        FFmpegBuild build = await FindAsync(server);

        Assert.That(build.Name, Is.EqualTo(VersionedName));
    }

    // The unauthenticated API allows 60 requests per IP per hour, and the app runs on shared addresses.
    [Test]
    public async Task The_page_of_the_release_is_read_when_the_API_is_rate_limited()
    {
        var server = new FakeServer(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                FFmpegBuilds.ReleasesUrl => RateLimited(),
                FFmpegBuilds.LatestPageUrl => Text(
                    $"""<a href="/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/{LatestName}" rel="nofollow"><span>{LatestName}</span></a>"""
                ),
                FFmpegBuilds.LatestDownloadUrl + "checksums.sha256" => Text(
                    $"{new string('0', 64)}  other.zip\n{s_sha256}  {LatestName}\n"
                ),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            }
        );

        FFmpegBuild build = await FindAsync(server);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((build.Name, build.Version), Is.EqualTo((LatestName, "8.1")));
            Assert.That(build.Download.Url, Is.EqualTo(FFmpegBuilds.LatestDownloadUrl + LatestName));
            Assert.That(build.Download.Checksum?.ToString(), Is.EqualTo($"SHA256 {s_sha256}"));
        }
    }

    [Test]
    public async Task The_end_of_the_rate_limit_is_told_when_the_page_cannot_be_read_either()
    {
        DateTimeOffset end = DateTimeOffset.FromUnixTimeSeconds(
            DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds()
        );
        var server = new FakeServer(request =>
            request.RequestUri!.AbsoluteUri == FFmpegBuilds.ReleasesUrl
                ? RateLimited(end)
                : new HttpResponseMessage(HttpStatusCode.InternalServerError)
        );

        var failure = await Assert.ThrowsAsync<RuntimeComponentException>(() => FindAsync(server));

        Assert.That(
            failure!.Message,
            Is.EqualTo(
                string.Format(FFmpegStrings.Failed_to_find_FFmpeg_release_rate_limited, end.ToLocalTime().ToString("t"))
            )
        );
    }

    [Test]
    public async Task A_network_that_blocks_the_API_is_not_told_as_a_rate_limit()
    {
        var server = new FakeServer(request =>
            request.RequestUri!.AbsoluteUri == FFmpegBuilds.ReleasesUrl
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("Access to this API has been blocked."),
                }
                : new HttpResponseMessage(HttpStatusCode.InternalServerError)
        );

        var failure = await Assert.ThrowsAsync<RuntimeComponentException>(() => FindAsync(server));

        Assert.That(
            (failure!.Kind, failure.Host, failure.StatusCode),
            Is.EqualTo((RuntimeComponentFailureKind.ServerError, "api.github.com", HttpStatusCode.Forbidden))
        );
    }

    [Test]
    public async Task An_API_that_fails_for_another_reason_is_the_failure()
    {
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        await Assert.ThrowsAsync<HttpRequestException>(() => FindAsync(server));
        Assert.That(server.Requests, Has.Length.EqualTo(1));
    }

    [Test]
    public async Task Releases_without_a_build_for_this_machine_are_told_so()
    {
        var failure = await Assert.ThrowsAsync<RuntimeComponentException>(() =>
            FindAsync(new FakeServer(_ => Text(Releases("ffmpeg-n8.1-latest-linux64-gpl-shared-8.1.tar.xz"))))
        );

        Assert.That(failure!.Message, Is.EqualTo(FFmpegStrings.Failed_to_find_FFmpeg_release));
    }

    private static string PageUrl(string name) => FFmpegBuilds.LatestDownloadUrl + name;

    private static string Releases(params string[] names) =>
        "["
        + string.Join(
            ",",
            names.Select(name =>
                $$"""
                {"assets":[{"name":"{{name}}","size":7,"digest":"sha256:{{s_sha256}}","browser_download_url":"{{PageUrl(
                    name
                )}}","url":"{{AssetUrl}}"}]}
                """
            )
        )
        + "]";

    private static HttpResponseMessage Text(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage RateLimited(DateTimeOffset? end = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { ReasonPhrase = "rate limit exceeded" };
        response.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
        if (end is { } time)
            response.Headers.TryAddWithoutValidation(
                "x-ratelimit-reset",
                time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
            );
        return response;
    }

    private static async Task<FFmpegBuild> FindAsync(FakeServer server)
    {
        using var client = new HttpClient(server);
        return await FFmpegBuilds.FindAsync(client, s_pattern, CancellationToken.None);
    }
}
