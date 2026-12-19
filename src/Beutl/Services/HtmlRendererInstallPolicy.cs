using Avalonia.Threading;
using Beutl.Html;
using Beutl.Language;
using Beutl.ViewModels.Dialogs;
using Beutl.Views.Dialogs;

namespace Beutl.Services;

/// <summary>
/// What the editor does when a page needs the browser that draws HTML clips and it is not installed: it asks the person
/// once, with a notification that opens the installation, and the clip draws nothing until it is installed.
/// </summary>
/// <remarks>
/// Nothing is downloaded without that answer, and drawing never waits for it: the notification stays until it is used or
/// closed, and the next frame after the installation draws the page.
/// </remarks>
internal sealed class HtmlRendererInstallPolicy(INotificationService notifications) : ICefInstallPolicy
{
    private int _asked;

    /// <summary>Raised, on a thread pool thread, after the browser was installed; the preview then draws the pages.</summary>
    public static event Action? Installed;

    public static void RaiseInstalled() => Installed?.Invoke();

    public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure)
    {
        failure = null;
        if (CefInstallation.FindInstalledRoot() is not null)
        {
            return true;
        }

        if (!CefInstaller.IsSupported)
        {
            failure = "The HTML renderer is not offered for this operating system and processor.";
            return false;
        }

        if (Interlocked.Exchange(ref _asked, 1) == 0)
        {
            notifications.ShowWarning(
                Strings.HtmlRendererTitle,
                Strings.HtmlRendererMissing,
                expiration: Timeout.InfiniteTimeSpan,
                actions: [new NotificationAction(Strings.HtmlRendererInstall, ShowInstallDialog)]);
        }

        failure = "The HTML renderer (CEF) is not installed. Install it from the notification, then draw the page again.";
        return false;
    }

    internal static void ShowInstallDialog()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var viewModel = new HtmlRendererInstallDialogViewModel();
            var dialog = new HtmlRendererInstallDialog { DataContext = viewModel };
            _ = dialog.ShowAsync();
            viewModel.Start();
        });
    }
}
