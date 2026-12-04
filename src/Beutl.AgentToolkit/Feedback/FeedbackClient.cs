using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.AgentToolkit.Feedback;

public enum FeedbackSendStatus
{
    Sent,
    RateLimited,
    Rejected,
    Unavailable,
}

public sealed record FeedbackSendResult(FeedbackSendStatus Status, string? FeedbackId = null, string? Message = null)
{
    public static FeedbackSendResult Sent(string feedbackId) => new(FeedbackSendStatus.Sent, feedbackId);

    public static FeedbackSendResult RateLimited(string message) => new(FeedbackSendStatus.RateLimited, Message: message);

    public static FeedbackSendResult Rejected(string message) => new(FeedbackSendStatus.Rejected, Message: message);

    public static FeedbackSendResult Unavailable(string message) => new(FeedbackSendStatus.Unavailable, Message: message);
}

// Sends an agent's report about Beutl itself to the same place the feedback page
// uses. The request carries only what the agent wrote and bounded environment
// facts; project content, paths, media names and prompts stay in the session.
public sealed class FeedbackClient : IDisposable
{
    public const string DefaultBaseUrl = "https://beutl.beditor.net";
    public const string BaseUrlEnvironmentVariable = "BEUTL_API_BASE_URL";
    public const string SessionIdEnvironmentVariable = "BEUTL_SESSION_ID";
    private const int MaxContextValueLength = 200;

    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _httpClient;
    private readonly string? _traceId;
    private readonly string _appVersion;
    private readonly string _os;

    public FeedbackClient(
        HttpClient httpClient,
        string? traceId = null,
        string? appVersion = null,
        string? os = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);

        _httpClient = httpClient;
        _traceId = Trim(traceId);
        _appVersion = Trim(appVersion) ?? "Unknown";
        _os = Trim(os) ?? Trim(RuntimeInformation.OSDescription) ?? "Unknown";
    }

    public static FeedbackClient CreateDefault(HttpMessageHandler? handler = null, string? traceId = null)
    {
        var httpClient = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        httpClient.BaseAddress = new Uri(ResolveBaseUrl(Environment.GetEnvironmentVariable(BaseUrlEnvironmentVariable)));
        // Feedback is useful only while the agent still has the turn's context, and a
        // stalled request must not hold the turn open. One retry is not worth the wait.
        httpClient.Timeout = TimeSpan.FromSeconds(15);
        return new FeedbackClient(
            httpClient,
            string.IsNullOrWhiteSpace(traceId)
                ? Environment.GetEnvironmentVariable(SessionIdEnvironmentVariable)
                : traceId,
            BeutlApplication.Version,
            RuntimeInformation.OSDescription);
    }

    public async ValueTask<FeedbackSendResult> SendAsync(
        string category,
        string title,
        string message,
        string? tool,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        var payload = new FeedbackPayload(
            category, title, message, Trim(tool), Trim(errorCode), _traceId, _appVersion, _os);

        try
        {
            using HttpResponseMessage response = await _httpClient
                .PostAsJsonAsync("/api/v3/feedback", payload, s_jsonOptions, cancellationToken)
                .ConfigureAwait(false);

            string responseText = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                string? errorMessage = ReadError(responseText);
                string messageFromServer = string.IsNullOrWhiteSpace(errorMessage)
                    ? $"The feedback service returned HTTP {(int)response.StatusCode}."
                    : errorMessage;

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return FeedbackSendResult.RateLimited(messageFromServer);
                }

                // Only a body the service could not accept as a report is a
                // validation failure. A missing endpoint or a service error is
                // unavailable, so the agent is not told its valid report was wrong.
                return response.StatusCode is HttpStatusCode.BadRequest
                    or HttpStatusCode.RequestEntityTooLarge
                    or HttpStatusCode.UnprocessableEntity
                    ? FeedbackSendResult.Rejected(messageFromServer)
                    : FeedbackSendResult.Unavailable(messageFromServer);
            }

            string? feedbackId = ReadFeedbackId(responseText);
            return string.IsNullOrWhiteSpace(feedbackId)
                ? FeedbackSendResult.Unavailable("The feedback service returned an unexpected response.")
                : FeedbackSendResult.Sent(feedbackId);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return FeedbackSendResult.Unavailable("The feedback request timed out.");
        }
        catch (HttpRequestException)
        {
            return FeedbackSendResult.Unavailable("The feedback service could not be reached.");
        }
        catch (JsonException)
        {
            return FeedbackSendResult.Unavailable("The feedback service returned an unexpected response.");
        }
    }

    public void Dispose() => _httpClient.Dispose();

    internal static string ResolveBaseUrl(string? configured)
    {
        return Uri.TryCreate(configured?.Trim(), UriKind.Absolute, out Uri? uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
               && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri.AbsoluteUri.TrimEnd('/')
            : DefaultBaseUrl;
    }

    private static string? ReadFeedbackId(string responseText)
    {
        using JsonDocument document = JsonDocument.Parse(responseText);
        return document.RootElement.ValueKind == JsonValueKind.Object
               && document.RootElement.TryGetProperty("id", out JsonElement id)
               && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;
    }

    private static string? ReadError(string responseText)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(responseText);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("message", out JsonElement messageElement)
                   && messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Trim(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= MaxContextValueLength ? trimmed : trimmed[..MaxContextValueLength];
    }

    private sealed record FeedbackPayload(
        string Category,
        string Title,
        string Message,
        string? Tool,
        string? ErrorCode,
        string? TraceId,
        string AppVersion,
        string Os);
}
