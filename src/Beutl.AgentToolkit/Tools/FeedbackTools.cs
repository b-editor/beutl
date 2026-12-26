using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Feedback;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record SendFeedbackResponse(string FeedbackId, string Message);

[McpServerToolType]
public sealed class FeedbackTools(FeedbackClient feedback) : ToolBase
{
    private const int MaxTitleLength = 200;
    private const int MaxMessageLength = 8000;
    private const int MaxContextLength = 200;

    [McpServerTool(Name = "send_feedback")]
    [Description(
        "Sends a report about Beutl itself to the Beutl developers, on your own judgment. Use it when a built-in tool behaves incorrectly or inconsistently, a documented capability is missing, or a result would mislead a careful user, especially when you had to work around a defect. Do not report expected validation failures, locked elements, missing files, user cancellations, or mistakes in your own arguments; fix those and continue. Do not include project content, file paths, media names, prompts, or user identity in the title or message; free text is sent as written. Send at most one report per distinct problem per turn and combine related observations. The report carries the Beutl version, OS, the tool and error code you name, and a per-launch trace ID when one is available. Feedback is not a blocker: when it fails, continue the task."
    )]
    public async ValueTask<ToolResult<SendFeedbackResponse>> SendFeedback(
        [Description(
            "One of: bug_report (Beutl behaved incorrectly), feature_request (a capability is missing or insufficient), question (the documented behavior is unclear), other."
        )]
            string category,
        [Description(
            "A one-sentence title that names the affected tool or behavior, such as 'split_elements reports a cut that did not happen'. Max 200 characters."
        )]
            string title,
        [Description(
            "What happened and what you expected. Name the steps, the observed result and the expected result; do not include project content, paths, media names or prompts. Max 8000 characters."
        )]
            string message,
        [Description(
            "Optional built-in tool name whose behavior prompted the report, such as apply_edit or render_still. Max 200 characters."
        )]
            string? tool = null,
        [Description(
            "Optional error code the tool returned, such as validation_rejected or stale_handle. Max 200 characters."
        )]
            string? errorCode = null,
        CancellationToken cancellationToken = default
    )
    {
        if (!TryNormalizeCategory(category, out string normalizedCategory))
        {
            return ToolResult<SendFeedbackResponse>.Failure(
                ErrorCode.ValidationRejected,
                $"Unknown feedback category '{category}'.",
                category,
                "Use one of: bug_report, feature_request, question, other."
            );
        }

        string trimmedTitle = title?.Trim() ?? string.Empty;
        if (trimmedTitle.Length is 0 or > MaxTitleLength)
        {
            return ToolResult<SendFeedbackResponse>.Failure(
                ErrorCode.ValidationRejected,
                $"The feedback title must be 1 to {MaxTitleLength} characters.",
                null,
                "Send a one-sentence title that names the affected tool or behavior."
            );
        }

        string trimmedMessage = message?.Trim() ?? string.Empty;
        if (trimmedMessage.Length is 0 or > MaxMessageLength)
        {
            return ToolResult<SendFeedbackResponse>.Failure(
                ErrorCode.ValidationRejected,
                $"The feedback message must be 1 to {MaxMessageLength} characters.",
                null,
                "Shorten the report to the observed and expected behavior, without project content."
            );
        }

        FeedbackSendResult result = await feedback
            .SendAsync(
                normalizedCategory,
                trimmedTitle,
                trimmedMessage,
                Normalize(tool),
                Normalize(errorCode),
                cancellationToken
            )
            .ConfigureAwait(false);

        return result.Status switch
        {
            FeedbackSendStatus.Sent => ToolResult<SendFeedbackResponse>.Success(
                new SendFeedbackResponse(result.FeedbackId!, "Feedback sent to the Beutl developers.")
            ),
            FeedbackSendStatus.RateLimited => ToolResult<SendFeedbackResponse>.Failure(
                ErrorCode.FeedbackRateLimited,
                result.Message ?? "Too much feedback was sent recently.",
                null,
                "Do not retry this turn; mention the problem in your final answer instead."
            ),
            FeedbackSendStatus.Rejected => ToolResult<SendFeedbackResponse>.Failure(
                ErrorCode.ValidationRejected,
                result.Message ?? "The feedback service rejected the report.",
                null,
                "Adjust the report only if the tool description names the limit; otherwise continue the task."
            ),
            _ => ToolResult<SendFeedbackResponse>.Failure(
                ErrorCode.FeedbackUnavailable,
                result.Message ?? "The feedback service is unavailable.",
                null,
                "Continue the task without feedback; do not retry more than once."
            ),
        };
    }

    private static bool TryNormalizeCategory(string? value, out string category)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "bug_report" or "bug":
                category = "bug_report";
                return true;
            case "feature_request" or "feature":
                category = "feature_request";
                return true;
            case "question":
                category = "question";
                return true;
            case "other":
                category = "other";
                return true;
            default:
                category = string.Empty;
                return false;
        }
    }

    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= MaxContextLength ? trimmed : trimmed[..MaxContextLength];
    }
}
