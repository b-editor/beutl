using Beutl.Api.Clients;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Refit;

namespace Beutl.Editor.Components.Helpers;

public static class DefaultExceptionHandler
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(DefaultExceptionHandler));

    public static ValueTask Handle(this Exception exception, INotificationService notifications)
        => HandleCore(exception, notifications, s_logger);

    internal static async ValueTask HandleCore(this Exception exception, INotificationService notifications, ILogger logger)
    {
        if (exception is ApiException apiError)
        {
            try
            {
                var err = await apiError.GetContentAsAsync<ApiErrorResponse>();
                notifications.ShowError(Strings.APIError, err?.Message ?? apiError.Message);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error while handling API error: {ApiContent}", apiError.Content);
                notifications.ShowError(Strings.APIError, apiError.Message);
            }
        }
        else if (exception is ApiRequestException apiRequest)
        {
            // Keep foreground request timeouts visible (HttpClient wraps TimeoutException in TaskCanceledException).
            bool isUserCancellation = apiRequest.InnerException is OperationCanceledException oce
                && oce.InnerException is not TimeoutException;
            if (!isUserCancellation)
            {
                logger.LogWarning(apiRequest, "An API request failed.");
                notifications.ShowError(
                    Strings.APIError,
                    apiRequest.InnerException?.InnerException?.Message
                    ?? apiRequest.InnerException?.Message
                    ?? apiRequest.Message);
            }
        }
        else if (exception is AuthenticationRequiredException)
        {
            // The sign-in ended while a request needed it. That is not a fault of the app, so it is no error in the log.
            logger.LogWarning(exception, "A request needs a sign-in that has ended.");
            notifications.ShowError(SettingsStrings.Account, MessageStrings.SigninInvalid);
        }
        else if (exception is ProjectStateDivergedException diverged)
        {
            // Persist and rollback both failed; the editor and the saved file are out of sync. Ask
            // the user to reopen the project, and log the full chain for diagnosis.
            logger.LogError(diverged, "Project state diverged: persist and rollback both failed.");
            notifications.ShowError(Strings.Error, MessageStrings.ProjectStateDiverged);
        }
        else if (exception is not OperationCanceledException)
        {
            // Log as well as show: a toast is transient and dropped if no handler is registered, so
            // this keeps a durable trace.
            logger.LogError(exception, "Unhandled exception surfaced to the user.");
            notifications.ShowError(Strings.Error, exception.Message);
        }
    }
}
