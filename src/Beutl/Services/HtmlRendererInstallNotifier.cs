using Beutl.Html;

namespace Beutl.Services;

/// <summary>
/// Tells the person, with a notification, when the download of the browser that draws HTML clips failed, and why. The download
/// itself asks nothing and shows its progress in the title bar's status; this is only for the failure, which nobody would otherwise
/// see in a status that is closed.
/// </summary>
/// <remarks>
/// A page that needs the browser tries the download again after a delay, so a person who is offline would be told every time. The
/// same reason is told once, until a download works.
/// </remarks>
internal sealed class HtmlRendererInstallNotifier : IDisposable
{
    private readonly INotificationService _notifications;
    private readonly IDisposable _subscription;
    private string? _told;

    /// <summary>Starts telling the person of each failed download that <paramref name="statuses"/> reports, until it is disposed.</summary>
    /// <param name="statuses">What the installation says as it goes on, which <see cref="HtmlRendererStatus.ObserveInstall"/> gives.</param>
    /// <param name="notifications">Where the person is told.</param>
    public HtmlRendererInstallNotifier(IObservable<CefInstallStatus> statuses, INotificationService notifications)
    {
        _notifications = notifications;
        _subscription = statuses.Subscribe(OnStatusChanged);
    }

    public void Dispose() => _subscription.Dispose();

    private void OnStatusChanged(CefInstallStatus status)
    {
        switch (status.State)
        {
            case CefInstallState.Failed when status.Failure is { } reason:
                if (!string.Equals(Interlocked.Exchange(ref _told, reason), reason, StringComparison.Ordinal))
                {
                    _notifications.ShowError(
                        Strings.HtmlRendererTitle,
                        string.Format(CultureInfo.CurrentCulture, Strings.HtmlRendererInstallFailed, reason));
                }

                break;
            case CefInstallState.Idle:
                // CEF is installed, so a failure after this one is news.
                Volatile.Write(ref _told, null);
                break;
        }
    }
}
