using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Beutl.Editor.Components.WebBrowserTab;

namespace Beutl.HeadlessUITests;

internal static class BrowserAdBlockTestRules
{
    // Known, small filters exercise rule semantics without depending on CI scheduling.
    // The production request and regex deadlines are covered by the matching budget tests.
    internal static BrowserAdBlockRules Parse(string text, TimeProvider? timeProvider = null) =>
        BrowserAdBlockRules.Parse(text, timeProvider ?? new FrozenTimeProvider(), Regex.InfiniteMatchTimeout);

    // Writes the cache file as the store keeps it, with the age the test needs.
    internal static async Task SeedCacheAsync(string path, string[] urls, string text, DateTimeOffset updatedAt)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(
            path,
            JsonSerializer.Serialize(
                new
                {
                    Version = 1,
                    Urls = urls,
                    UpdatedAt = updatedAt,
                    Text = text,
                }
            )
        );
    }

    internal sealed class FrozenTimeProvider : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    // Serves Response, or what respond gives for the requested address, as the filter list and counts the requests.
    internal sealed class FilterResponseHandler(Func<Uri, string>? respond = null) : HttpMessageHandler
    {
        internal string Response = "[Adblock Plus 2.0]\n||ads.example.test^";
        internal int Requests;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests++;
            string text = respond?.Invoke(request.RequestUri!) ?? Response;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
        }
    }
}
