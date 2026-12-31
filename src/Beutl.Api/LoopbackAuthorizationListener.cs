using System.Globalization;
using System.Net;
using System.Net.Mime;
using System.Net.Sockets;
using System.Text;
using Beutl.Language;

namespace Beutl.Api;

internal static class LoopbackAuthorizationListener
{
    // The error that the server returns when the user declines on the consent page.
    private const string DeclinedError = "access_denied";

    public static int GetRandomUnusedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    public static HttpListener StartListener(string redirectUri)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();
        return listener;
    }

    public static async Task<string> GetResponseFromListener(
        HttpListener listener, string expectedState, string expectedIssuer, CancellationToken ct)
    {
        using var registration = ct.Register(listener.Stop);
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            var query = context.Request.QueryString;
            string? code = query.Get("code");
            string? error = query.Get("error");
            if (context.Request.HttpMethod != "GET"
                || query.GetValues("state") is not { Length: 1 } || query.Get("state") != expectedState
                || query.GetValues("iss") is not { Length: 1 } || query.Get("iss") != expectedIssuer
                || (string.IsNullOrWhiteSpace(code) == string.IsNullOrWhiteSpace(error))
                || query.GetValues(code is null ? "error" : "code") is not { Length: 1 })
            {
                context.Response.StatusCode = 400;
                context.Response.Close();
                continue;
            }
            byte[] page = Encoding.UTF8.GetBytes(CreateResultPage(error));
            context.Response.ContentType = $"{MediaTypeNames.Text.Html}; charset=utf-8";
            context.Response.ContentLength64 = page.Length;
            context.Response.Headers["Cache-Control"] = "no-store";
            await context.Response.OutputStream.WriteAsync(page, ct).ConfigureAwait(false);
            context.Response.Close();
            // To the callers, declining is the same as canceling in Beutl.
            if (error == DeclinedError) throw new OperationCanceledException("The user declined the device authorization.");
            if (error is not null) throw new InvalidOperationException("Device authorization failed.");
            return code!;
        }
    }

    private static string CreateResultPage(string? error)
    {
        (string result, string title, string message) = error switch
        {
            null => ("signed-in", MessageStrings.SignInPage_SignedIn, MessageStrings.SignInPage_Return),
            DeclinedError => ("canceled", MessageStrings.SignInPage_Canceled, MessageStrings.SignInPage_Return),
            _ => ("failed", MessageStrings.SignInPage_Failed, MessageStrings.SignInPage_Retry),
        };
        // The texts are in English where Beutl has no translation, whatever the language of the system is.
        string language = LocalizeService.Instance.ResolveSupportedCulture(CultureInfo.CurrentUICulture)?.Name ?? "en";
        string logo = Convert.ToBase64String(Encoding.UTF8.GetBytes(ReadResource("logo.svg")));

        return ReadResource("index.html")
            .Replace("{{Language}}", language)
            .Replace("{{Result}}", result)
            .Replace("{{Title}}", WebUtility.HtmlEncode(title))
            .Replace("{{Message}}", WebUtility.HtmlEncode(message))
            .Replace("{{Logo}}", $"data:image/svg+xml;base64,{logo}");
    }

    private static string ReadResource(string name)
    {
        using Stream stream =
            typeof(BeutlApiApplication).Assembly.GetManifestResourceStream($"Beutl.Api.Resources.{name}")
            ?? throw new Exception("Embedded resource not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
