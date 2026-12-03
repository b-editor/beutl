using Beutl.Api;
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
            notifications.ShowError(
                SettingsStrings.Account,
                MessageStrings.SigninInvalid,
                actions:
                [
                    new(SettingsStrings.SignIn,
                        () => _ = _beutlApiApplication.SignInAsync(default))
                ]);
        };
        Task = Task.Run(async () =>
        {
            using (Activity? activity = Telemetry.StartActivity(nameof(AuthenticationTask)))
            {
                try
                {
                    await _beutlApiApplication.RestoreUserAsync(activity, CancellationToken.None);
                }
                catch (Exception ex) when (_beutlApiApplication.IsDisposed
                    && ex is OperationCanceledException or ObjectDisposedException)
                {
                    // Shutdown cancellation is a normal exit, not a failed authentication:
                    // the lifetime token is canceled when the application is disposed, so
                    // skip the error telemetry and the sign-in prompts.
                }
                catch (Exception e)
                {
                    activity?.SetStatus(ActivityStatusCode.Error);
                    _logger.LogError(e, "An error occurred during authentication");
                    // An API error leaves the user signed out without a notification of its own; a rejected
                    // sign-in has raised SignInRejected by now.
                    if (e is not ApiException)
                    {
                        await e.Handle(notifications);
                    }
                }
            }
        });
    }

    public override Task Task { get; }
}
