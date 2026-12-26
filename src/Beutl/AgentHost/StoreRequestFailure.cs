using System.Net;
using Beutl.AgentToolkit.Common;
using Beutl.Api.Clients;
using Beutl.Api.Services;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Refit;

namespace Beutl.AgentHost;

// Classifies a Store request that failed because the Store was unreachable or answered with an error, so that both the
// extension tools and the Store project tools word it the same way. Anything else stays an unexpected tool fault.
internal static class StoreRequestFailure
{
    internal const string CouldNotBeReached = "The Beutl Store could not be reached.";
    internal const string RetryHint = "Try again later.";

    private static readonly ILogger s_logger = Log.CreateLogger(typeof(StoreRequestFailure));

    // The Store did not answer, or answered with an error: the connection failed, a name did not resolve, the request
    // timed out, or the status was not a success. That is not a fault of Beutl, so it is not an internal_error.
    internal static bool IsStoreRequestFailure(Exception exception, CancellationToken cancellationToken)
    {
        // What a cancelled call throws is the cancellation's doing, not the Store's.
        if (cancellationToken.IsCancellationRequested)
            return false;

        // Refit wraps what the transport threw; StoreProjects wraps the ApiException the Store answered with.
        return Unwrap(exception)
            is ApiException
                or HttpRequestException
                or OperationCanceledException { InnerException: TimeoutException };
    }

    internal static ToolError ToToolError(Exception exception, string? target, string hint)
    {
        s_logger.LogWarning(exception, "A Beutl Store request failed.");
        HttpStatusCode? status = StatusCode(exception);
        return new ToolError(
            "store_request_failed",
            status is { } answered ? $"The Beutl Store answered with an error ({(int)answered})." : CouldNotBeReached,
            target,
            hint
        );
    }

    internal static HttpStatusCode? StatusCode(Exception exception) =>
        Unwrap(exception) switch
        {
            ApiException api => api.StatusCode,
            HttpRequestException { StatusCode: { } code } => code,
            _ => null,
        };

    private static Exception Unwrap(Exception exception)
    {
        while (true)
        {
            Exception? inner = exception switch
            {
                ApiRequestException { InnerException: { } requestInner } => requestInner,
                StoreProjectException { InnerException: { } storeInner } => storeInner,
                _ => null,
            };
            if (inner is null)
                return exception;
            exception = inner;
        }
    }
}
