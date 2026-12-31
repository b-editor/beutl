using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.ExtensionsPages;

// Runs a store page command while isBusy is set. A cancellation from the page's lifetime is dropped; any
// other failure is reported and logged, as an error unless the sign-in has ended.
internal static class StorePageCommand
{
    public static async Task RunAsync(INotificationService notifications,
        ReactivePropertySlim<bool> isBusy,
        string? activityName,
        CancellationToken lifetime,
        ILogger logger,
        Func<Activity?, Task> body,
        ReactivePropertySlim<string?>? statusText = null)
    {
        using Activity? activity = activityName is null ? null : Telemetry.StartActivity(activityName);

        try
        {
            isBusy.Value = true;
            await body(activity);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (AuthenticationRequiredException e)
        {
            // The handler logs it. An ended sign-in is no error of the command.
            await e.Handle(notifications);
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            await e.Handle(notifications);
            logger.LogError(e, "An unexpected error has occurred.");
        }
        finally
        {
            statusText?.Value = null;
            isBusy.Value = false;
        }
    }
}
