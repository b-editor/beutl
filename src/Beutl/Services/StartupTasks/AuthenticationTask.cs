using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Api.Services.KeyProtection;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Refit;

namespace Beutl.Services.StartupTasks;

public sealed class AuthenticationTask : StartupTask
{
    private readonly ILogger<AuthenticationTask> _logger = Log.CreateLogger<AuthenticationTask>();
    private readonly BeutlApiApplication _beutlApiApplication;

    public AuthenticationTask(BeutlApiApplication beutlApiApplication, INotificationService notifications)
    {
        _beutlApiApplication = beutlApiApplication;
        // Raised by the request that finds the saved sign-in rejected, at startup or at any time after it.
        beutlApiApplication.SignInRejected += (_, _) =>
        {
            // Removes the saved file as well, so that the next start does not send the rejected token again.
            _beutlApiApplication.SignOut();
            OfferSignIn(notifications);
        };
        Task = Task.Run(async () =>
        {
            using (Activity? activity = Telemetry.StartActivity(nameof(AuthenticationTask)))
            {
                try
                {
                    await _beutlApiApplication.RestoreUserAsync(activity, CancellationToken.None);
                }
                catch (DeviceKeyUnavailableException ex)
                {
                    // The saved file stays: at the next start the user may allow what they refused now.
                    _logger.LogWarning(ex, "The saved sign-in could not be used.");
                    OfferSignIn(notifications);
                }
                catch (Exception ex)
                {
                    await HandleAuthErrorAsync(ex, _beutlApiApplication.IsDisposed, notifications, _logger, activity);
                }
            }
        });
    }

    public override Task Task { get; }

    private void OfferSignIn(INotificationService notifications)
        => notifications.ShowError(
            SettingsStrings.Account,
            MessageStrings.SigninInvalid,
            actions:
            [
                new(SettingsStrings.SignIn,
                    () => _ = _beutlApiApplication.SignInAsync(default))
            ]);

    internal static async ValueTask HandleAuthErrorAsync(
        Exception ex,
        bool isDisposed,
        INotificationService notifications,
        ILogger logger,
        Activity? activity = null)
    {
        if (isDisposed
            && ex is OperationCanceledException
                or ObjectDisposedException
                or ApiRequestException { InnerException: OperationCanceledException })
        {
            // Shutdown cancellation is a normal exit, not a failed authentication:
            // the lifetime token is canceled when the application is disposed, so
            // skip telemetry and sign-in prompts.
            return;
        }

        if (ex is ApiRequestException or ApiException or HttpRequestException or OperationCanceledException)
        {
            // An API, OAuth refresh transport, or timeout error leaves the user signed out without
            // surfacing an error toast; a rejected sign-in has raised SignInRejected by now.
            logger.LogWarning(ex, "An error occurred during authentication");
            return;
        }

        if (ex is AuthenticationRequiredException)
        {
            // The handler logs it. The sign-in ended meanwhile, which is no error of this task.
            await ex.Handle(notifications);
            return;
        }

        activity?.SetStatus(ActivityStatusCode.Error);
        logger.LogError(ex, "An error occurred during authentication");
        await ex.Handle(notifications);
    }
}
