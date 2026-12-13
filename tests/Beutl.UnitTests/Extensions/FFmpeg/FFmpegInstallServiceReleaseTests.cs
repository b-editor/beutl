using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Beutl.Extensions.FFmpeg;
using Microsoft.Extensions.Logging;

namespace Beutl.UnitTests.Extensions.FFmpeg;

[TestFixture]
public sealed class FFmpegInstallServiceReleaseTests
{
    private const string ApiUrl = "https://api.github.com/repos/FFmpeg-Builds/FFmpeg-Builds/releases";
    private const string AssetsPageUrl = "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/expanded_assets/latest";
    private const string DownloadUrlPrefix = "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/";

    [SetUp]
    public void RequireBtbNAsset()
    {
        if (!IsBtbNPlatform)
            Assert.Ignore("The BtbN asset pattern is not defined for this platform.");
    }

    [Test]
    public async Task Find_ReadsTheAssetFromTheApi()
    {
        string name = AssetName();
        var handler = new RecordingHandler(_ => Json(ReleaseJson(name)));

        GitHubAsset? asset = await FindAsync(handler);

        Assert.That(asset?.Name, Is.EqualTo(name));
        Assert.That(asset?.BrowserDownloadUrl, Is.EqualTo(DownloadUrlPrefix + name));
        Assert.That(handler.Requests, Is.EqualTo(new[] { ApiUrl }));
    }

    // The unauthenticated API allows 60 requests per IP per hour, and the app runs on shared addresses.
    [Test]
    public async Task Find_ReadsTheReleasePageWhenTheApiIsRateLimited()
    {
        string name = AssetName();
        var handler = new RecordingHandler(request => request.RequestUri!.AbsoluteUri switch
        {
            ApiUrl => RateLimited(),
            AssetsPageUrl => Html(AssetLink(name)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        GitHubAsset? asset = await FindAsync(handler);

        Assert.That(asset?.Name, Is.EqualTo(name));
        Assert.That(asset?.BrowserDownloadUrl, Is.EqualTo(DownloadUrlPrefix + name));
        Assert.That(handler.Requests, Is.EqualTo(new[] { ApiUrl, AssetsPageUrl }));
    }

    [Test]
    public async Task Find_ReportsTheResetTimeWhenBothSourcesAreRateLimited()
    {
        long reset = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
        var handler = new RecordingHandler(request => request.RequestUri!.AbsoluteUri == ApiUrl
            ? RateLimited(reset)
            : new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var ex = await Assert.ThrowsAsync<GitHubRateLimitException>(async () => await FindAsync(handler));

        Assert.That(ex!.ResetAt, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(reset)));
        Assert.That(handler.Requests, Is.EqualTo(new[] { ApiUrl, AssetsPageUrl }));
    }

    [Test]
    public async Task Find_ReturnsNoAssetForAForbiddenResponseThatIsNotARateLimit()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsoluteUri == ApiUrl
            ? Forbidden("""{"message":"Access to this API has been blocked."}""")
            : new HttpResponseMessage(HttpStatusCode.InternalServerError));

        GitHubAsset? asset = await FindAsync(handler);

        Assert.That(asset, Is.Null);
        Assert.That(handler.Requests, Is.EqualTo(new[] { ApiUrl, AssetsPageUrl }));
    }

    [Test]
    public async Task Find_DoesNotReadTheReleasePageWhenTheApiFailsForAnotherReason()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        GitHubAsset? asset = await FindAsync(handler);

        Assert.That(asset, Is.Null);
        Assert.That(handler.Requests, Is.EqualTo(new[] { ApiUrl }));
    }

    private static bool IsBtbNPlatform =>
        (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        && RuntimeInformation.OSArchitecture is Architecture.X64 or Architecture.Arm64;

    private static string AssetName() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.Arm64 when OperatingSystem.IsWindows() => "ffmpeg-n8.1-latest-winarm64-gpl-shared-8.1.zip",
        Architecture.Arm64 => "ffmpeg-n8.1-latest-linuxarm64-gpl-shared-8.1.tar.xz",
        _ when OperatingSystem.IsWindows() => "ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip",
        _ => "ffmpeg-n8.1-latest-linux64-gpl-shared-8.1.tar.xz",
    };

    private static string ReleaseJson(string name)
        => $$"""[{"assets":[{"name":"{{name}}","browser_download_url":"{{DownloadUrlPrefix}}{{name}}","url":"https://api.github.com/repos/FFmpeg-Builds/FFmpeg-Builds/releases/assets/1"}]}]""";

    private static string AssetLink(string name)
        => $"""<a href="/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/{name}" rel="nofollow" class="wb-break-all"><span class="text-bold">{name}</span></a>""";

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Html(string html)
        => new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static HttpResponseMessage RateLimited(long? resetEpochSeconds = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { ReasonPhrase = "rate limit exceeded" };
        response.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
        if (resetEpochSeconds is { } reset)
        {
            response.Headers.TryAddWithoutValidation(
                "x-ratelimit-reset", reset.ToString(CultureInfo.InvariantCulture));
        }
        return response;
    }

    private static HttpResponseMessage Forbidden(string body)
        => new(HttpStatusCode.Forbidden) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<GitHubAsset?> FindAsync(HttpMessageHandler handler)
    {
        MethodInfo find = typeof(FFmpegInstallService).GetMethod(
            "FindAssetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var client = new HttpClient(handler);
        return await (Task<GitHubAsset?>)find.Invoke(new FFmpegInstallService(), [client, CancellationToken.None])!;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(respond(request));
        }
    }
}

[TestFixture]
public sealed class FFmpegInstallServiceLoggingTests
{
    private static readonly Regex s_anyZipRegex = new(@"^ffmpeg-.*\.zip$", RegexOptions.CultureInvariant);

    [Test]
    public async Task InstallFromBtbNBuilds_WhenGitHubApiThrowsHttpRequestException_LogsSingleWarningAndReportsDetail()
    {
        var entries = new List<(LogLevel Level, string Message)>();
        var service = new FFmpegInstallService(new CapturingLogger(entries));
        var progressMessages = new List<string>();
        bool? completedResult = null;
        service.ProgressTextChanged += progressMessages.Add;
        service.Completed += success => completedResult = success;

        using var client = new HttpClient(new ThrowingHandler(_ => new HttpRequestException("Name resolution failed")));

        await service.InstallFromBtbNBuildsAsync(client, s_anyZipRegex);

        Assert.Multiple(() =>
        {
            Assert.That(completedResult, Is.False);
            Assert.That(entries.Count(e => e.Level >= LogLevel.Error), Is.EqualTo(0));
            Assert.That(entries.Count(e => e.Level == LogLevel.Warning), Is.EqualTo(1));
            Assert.That(progressMessages.Last(), Does.Contain("Name resolution failed"));
        });
    }

    [Test]
    public void InstallFromBtbNBuilds_WhenCanceledDuringReleaseFetch_PropagatesOperationCanceledException()
    {
        var entries = new List<(LogLevel Level, string Message)>();
        var service = new FFmpegInstallService(new CapturingLogger(entries));
        service.Cancel();

        using var client = new HttpClient(new ThrowingHandler(ct =>
        {
            ct.ThrowIfCancellationRequested();
            return new InvalidOperationException("Should have been canceled");
        }));

        Assert.CatchAsync<OperationCanceledException>(
            () => service.InstallFromBtbNBuildsAsync(client, s_anyZipRegex));
        Assert.That(entries.Any(e => e.Level >= LogLevel.Error), Is.False);
    }

    private sealed class ThrowingHandler(Func<CancellationToken, Exception> createException) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw createException(cancellationToken);
    }

    private sealed class CapturingLogger(List<(LogLevel Level, string Message)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
