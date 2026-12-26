using System.Net;
using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Feedback;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class FeedbackToolsTests
{
    [Test]
    public async Task Send_feedback_posts_the_report_and_returns_the_feedback_id()
    {
        (FeedbackTools tools, StubHandler handler) = CreateTools(HttpStatusCode.Created, """{"id":"feedback-1"}""");

        ToolResult<SendFeedbackResponse> result = await tools.SendFeedback(
            "bug_report",
            "split_elements reports a cut that did not happen",
            "Passing a time between two clips created no element.",
            "split_elements",
            "validation_rejected"
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value!.FeedbackId, Is.EqualTo("feedback-1"));
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
            Assert.That(handler.Requests[0].Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(handler.Requests[0].Uri!.AbsolutePath, Is.EqualTo("/api/v3/feedback"));
        });

        using JsonDocument document = JsonDocument.Parse(handler.Requests[0].Body!);
        JsonElement payload = document.RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(payload.GetProperty("category").GetString(), Is.EqualTo("bug_report"));
            Assert.That(
                payload.GetProperty("title").GetString(),
                Is.EqualTo("split_elements reports a cut that did not happen")
            );
            Assert.That(
                payload.GetProperty("message").GetString(),
                Is.EqualTo("Passing a time between two clips created no element.")
            );
            Assert.That(payload.GetProperty("tool").GetString(), Is.EqualTo("split_elements"));
            Assert.That(payload.GetProperty("errorCode").GetString(), Is.EqualTo("validation_rejected"));
            Assert.That(payload.GetProperty("traceId").GetString(), Is.EqualTo("trace-1"));
            Assert.That(payload.GetProperty("appVersion").GetString(), Is.EqualTo("2.0.0"));
            Assert.That(payload.GetProperty("os").GetString(), Is.EqualTo("macOS"));
        });
    }

    [Test]
    public async Task Send_feedback_accepts_the_short_category_names()
    {
        (FeedbackTools tools, StubHandler handler) = CreateTools(HttpStatusCode.Created, """{"id":"feedback-2"}""");

        ToolResult<SendFeedbackResponse> result = await tools.SendFeedback(
            "feature",
            "Add a mute tool",
            "A clip mute tool is missing."
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using JsonDocument document = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.That(document.RootElement.GetProperty("category").GetString(), Is.EqualTo("feature_request"));
    }

    [Test]
    public async Task A_rate_limited_report_is_not_retried_by_the_tool()
    {
        (FeedbackTools tools, _) = CreateTools(
            HttpStatusCode.TooManyRequests,
            """{"error_code":"feedbackRateLimited","message":"Too much feedback was sent recently."}"""
        );

        ToolResult<SendFeedbackResponse> result = await tools.SendFeedback("bug_report", "A title", "A message.");

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.FeedbackRateLimited));
            Assert.That(result.Error.Message, Is.EqualTo("Too much feedback was sent recently."));
            Assert.That(result.Error.Hint, Does.Contain("Do not retry"));
        });
    }

    [Test]
    public async Task A_missing_endpoint_is_unavailable_not_a_validation_error()
    {
        (FeedbackTools tools, _) = CreateTools(
            HttpStatusCode.NotFound,
            """{"error_code":"unknown","message":"Not found."}"""
        );

        ToolResult<SendFeedbackResponse> result = await tools.SendFeedback("bug_report", "A title", "A message.");

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.FeedbackUnavailable));
            Assert.That(result.Error.Hint, Does.Contain("Continue the task"));
        });
    }

    [Test]
    public async Task CreateDefault_carries_the_trace_id_supplied_by_the_in_app_host()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent("""{"id":"feedback-in-app"}""", System.Text.Encoding.UTF8, "application/json"),
        });
        using var client = FeedbackClient.CreateDefault(handler, "trace-in-app");
        var tools = new FeedbackTools(client);

        ToolResult<SendFeedbackResponse> result = await tools.SendFeedback("bug_report", "A title", "A message.");

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using JsonDocument document = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.That(document.RootElement.GetProperty("traceId").GetString(), Is.EqualTo("trace-in-app"));
    }

    [Test]
    public async Task A_rejected_report_keeps_the_server_message()
    {
        (FeedbackTools tools, _) = CreateTools(
            HttpStatusCode.BadRequest,
            """{"error_code":"invalidRequestBody","message":"Invalid request body."}"""
        );

        ToolResult<SendFeedbackResponse> result = await tools.SendFeedback("bug_report", "A title", "A message.");

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Is.EqualTo("Invalid request body."));
        });
    }

    [Test]
    public async Task An_unreachable_service_is_not_a_reason_to_fail_the_turn()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("offline"));
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.test") };
        var tools = new FeedbackTools(new FeedbackClient(httpClient));

        ToolResult<SendFeedbackResponse> result = await tools.SendFeedback("bug_report", "A title", "A message.");

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.FeedbackUnavailable));
            Assert.That(result.Error.Hint, Does.Contain("Continue the task"));
        });
    }

    [Test]
    public async Task Invalid_input_is_rejected_before_a_request_is_sent()
    {
        (FeedbackTools tools, StubHandler handler) = CreateTools(HttpStatusCode.Created, """{"id":"feedback-3"}""");

        ToolResult<SendFeedbackResponse> unknownCategory = await tools.SendFeedback(
            "questionable",
            "A title",
            "A message."
        );
        ToolResult<SendFeedbackResponse> missingTitle = await tools.SendFeedback("bug_report", " ", "A message.");
        ToolResult<SendFeedbackResponse> tooLong = await tools.SendFeedback(
            "bug_report",
            new string('a', 201),
            "A message."
        );

        Assert.Multiple(() =>
        {
            Assert.That(unknownCategory.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(missingTitle.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(tooLong.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(handler.Requests, Is.Empty);
        });
    }

    [Test]
    public async Task Send_feedback_is_bound_through_mcp()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent("""{"id":"feedback-mcp"}""", System.Text.Encoding.UTF8, "application/json"),
        });
        var feedback = new FeedbackClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://example.test") },
            "trace-1",
            "2.0.0",
            "macOS"
        );
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory(),
            services => services.AddSingleton(feedback)
        );

        CallToolResult result = await server.Client.CallToolAsync(
            "send_feedback",
            new Dictionary<string, object?>
            {
                ["category"] = "bug_report",
                ["title"] = "A title",
                ["message"] = "A message.",
                ["errorCode"] = "validation_rejected",
            }
        );

        string text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        using JsonDocument document = JsonDocument.Parse(text);
        Assert.Multiple(() =>
        {
            Assert.That(document.RootElement.GetProperty("isSuccess").GetBoolean(), Is.True, text);
            Assert.That(
                document.RootElement.GetProperty("value").GetProperty("feedbackId").GetString(),
                Is.EqualTo("feedback-mcp")
            );
        });
    }

    [Test]
    public void ResolveBaseUrl_keeps_a_valid_origin_and_falls_back_for_a_query()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FeedbackClient.ResolveBaseUrl("https://example.test/"), Is.EqualTo("https://example.test"));
            Assert.That(FeedbackClient.ResolveBaseUrl("http://localhost:3001"), Is.EqualTo("http://localhost:3001"));
            Assert.That(
                FeedbackClient.ResolveBaseUrl("https://example.test/?token=1"),
                Is.EqualTo(FeedbackClient.DefaultBaseUrl)
            );
            Assert.That(FeedbackClient.ResolveBaseUrl(null), Is.EqualTo(FeedbackClient.DefaultBaseUrl));
        });
    }

    private static (FeedbackTools Tools, StubHandler Handler) CreateTools(HttpStatusCode status, string responseBody)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(responseBody, System.Text.Encoding.UTF8, "application/json"),
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.test") };
        var client = new FeedbackClient(httpClient, "trace-1", "2.0.0", "macOS");
        return (new FeedbackTools(client), handler);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri? Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri, body));
            return respond(request);
        }
    }
}
